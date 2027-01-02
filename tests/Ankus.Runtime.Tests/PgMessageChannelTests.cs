using System.Runtime.InteropServices;
using System.Text;

namespace Ankus.Runtime.Tests;

/// <summary>
/// Checks the native requests and managed rules of <see cref="PgMessageChannel"/> and <see cref="PgLatch"/> without
/// simulating PostgreSQL's queues.
/// </summary>
[TestClass]
public sealed unsafe class PgMessageChannelTests
{
    /// <summary>
    /// Creating passes the capacity and returns the segment handle, a capacity below PostgreSQL's minimum names it, and
    /// attaching reports a segment that no longer exists.
    /// </summary>
    [TestMethod]
    public void CreateAndAttachPassHandles()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = request => request._flags switch
        {
            0 when request._length == 8 => new() { _value = -1, _length = 64 },
            0 => new() { _value = 1, _context = 5, _length = uint.MaxValue },
            1 when request._value == 9 => default,
            1 => new() { _value = 1, _context = 6, _length = (nuint)request._value },
            _ => default,
        };
        using (PgMessageChannel created = PgMessageChannel.Create(4096))
        {
            Assert.AreEqual(uint.MaxValue, created.Handle);
        }

        ArgumentOutOfRangeException small = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgMessageChannel.Create(8));
        Assert.AreEqual("capacity", small.ParamName);
        Assert.Contains("at least 64 bytes", small.Message);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgMessageChannel.Create(-1));
        Assert.IsFalse(PgMessageChannel.TryAttach(9, out PgMessageChannel? missing));
        Assert.IsNull(missing);
        Assert.ThrowsExactly<InvalidOperationException>(() => PgMessageChannel.Attach(9));
        using (PgMessageChannel attached = PgMessageChannel.Attach(uint.MaxValue - 1))
        {
            Assert.AreEqual(uint.MaxValue - 1, attached.Handle);
        }

        Assert.IsTrue(fixture.Requests.All(static request => request._operation == NativeMemoryOperation.MessageQueue));
        Assert.AreSequenceEqual([0, 5, 0, 1, 1, 1, 5], fixture.Requests.Select(static request => request._flags));
        Assert.AreEqual((nuint)4096, fixture.Requests[0]._length);
        Assert.AreEqual(5, fixture.Requests[1]._context);
        Assert.AreEqual(unchecked((nint)(uint.MaxValue - 1)), fixture.Requests[5]._value);
        Assert.AreEqual(6, fixture.Requests[6]._context);
        fixture.Handler = static _ => new() { _value = 1, _context = 0 };
        Assert.ThrowsExactly<InvalidOperationException>(() => PgMessageChannel.Create(4096));
    }

    /// <summary>
    /// Sends pass the message and whole-millisecond timeout. After a timeout or an exception, only the same bytes may
    /// be sent until a send finishes or reports a detach.
    /// </summary>
    [TestMethod]
    public void UnfinishedSendsRequireTheSameMessage()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        Queue<Func<NativeMemoryRequest, NativeMemoryResult>> replies = new();
        List<byte[]> sent = [];
        fixture.Handler = request =>
        {
            if (request._flags == 0)
            {
                return new() { _value = 1, _context = 5, _length = 77 };
            }

            if (request._flags == 3)
            {
                sent.Add(new ReadOnlySpan<byte>((void*)request._data, checked((int)request._length)).ToArray());
                return replies.Dequeue()(request);
            }

            return default;
        };
        using PgMessageChannel channel = PgMessageChannel.Create(4096);
        byte[] first = [1, 2, 3];
        replies.Enqueue(static _ => new() { _value = 1 });
        Assert.AreEqual(PgMessageChannelResult.TimedOut, channel.Send(first, TimeSpan.Zero));
        Assert.ThrowsExactly<InvalidOperationException>(() => channel.Send([1, 2]));
        replies.Enqueue(static _ => throw new PgException("57014", "canceling statement due to user request"));
        Assert.ThrowsExactly<PgQueryCanceledException>(() => channel.Send(first, TimeSpan.FromMilliseconds(int.MaxValue)));
        Assert.ThrowsExactly<InvalidOperationException>(() => channel.Send([]));
        replies.Enqueue(static _ => new() { _value = 3 });
        Assert.AreEqual(PgMessageChannelResult.Terminated, channel.Send(first));
        replies.Enqueue(static _ => new() { _value = 0 });
        Assert.AreEqual(PgMessageChannelResult.Success, channel.Send(first));
        replies.Enqueue(static _ => new() { _value = 1 });
        Assert.AreEqual(PgMessageChannelResult.TimedOut, channel.Send([], TimeSpan.FromMilliseconds(5)));
        replies.Enqueue(static _ => new() { _value = 2 });
        Assert.AreEqual(PgMessageChannelResult.Detached, channel.Send([]));
        replies.Enqueue(static _ => new() { _value = 4 });
        Assert.ThrowsExactly<InvalidOperationException>(() => channel.Send([9]));
        Assert.ThrowsExactly<InvalidOperationException>(() => channel.Send([8]));
        Assert.IsEmpty(replies);
        Assert.HasCount(7, sent);
        Assert.IsTrue(sent.Take(4).All(message => message.AsSpan().SequenceEqual(first)));
        Assert.AreSequenceEqual([0, int.MaxValue, -1, -1, 5, -1, -1],
            fixture.Requests.Where(static request => request._flags == 3).Select(static request => (int)request._value));
        int before = fixture.Requests.Count;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => channel.Send([9], TimeSpan.FromTicks(1)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => channel.Send([9], TimeSpan.FromMilliseconds(-1)));
        Assert.HasCount(before, fixture.Requests);
    }

    /// <summary>
    /// Receives copy the borrowed message, return an empty array for every other result, including a latch wakeup, and
    /// reject malformed replies.
    /// </summary>
    [TestMethod]
    public void ReceivesCopyMessages()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        byte[] native = [0, 0xFF, 0x80, 7];
        fixed (byte* address = native)
        {
            nint data = (nint)address;
            NativeMemoryResult reply = default;
            fixture.Handler = request => request._flags == 0 ? new() { _value = 1, _context = 5, _length = 77 } : reply;
            using PgMessageChannel channel = PgMessageChannel.Create(4096);
            reply = new() { _value = 0, _data = data, _length = (nuint)native.Length };
            Assert.AreEqual(PgMessageChannelResult.Success, channel.Receive(out byte[] message, TimeSpan.FromMilliseconds(3)));
            native[0] = 42;
            Assert.AreSequenceEqual(new byte[] { 0, 0xFF, 0x80, 7 }, message);
            reply = new() { _value = 0 };
            Assert.AreEqual(PgMessageChannelResult.Success, channel.Receive(out byte[] empty));
            Assert.IsEmpty(empty);
            reply = new() { _value = 1, _data = data, _length = 4 };
            Assert.AreEqual(PgMessageChannelResult.TimedOut, channel.Receive(out byte[] timedOut, TimeSpan.Zero));
            Assert.IsEmpty(timedOut);
            reply = new() { _value = 2 };
            Assert.AreEqual(PgMessageChannelResult.Detached, channel.Receive(out _));
            reply = new() { _value = 3 };
            Assert.AreEqual(PgMessageChannelResult.Terminated, channel.Receive(out _));
            reply = new() { _value = 4, _data = data, _length = 4 };
            Assert.AreEqual(PgMessageChannelResult.Woken, channel.Receive(out byte[] woken));
            Assert.IsEmpty(woken);
            reply = new() { _value = 0, _length = 4 };
            Assert.ThrowsExactly<InvalidOperationException>(() => channel.Receive(out _));
            reply = new() { _value = 0, _data = data, _length = 0x40000000 };
            Assert.ThrowsExactly<InvalidOperationException>(() => channel.Receive(out _));
            reply = new() { _value = -1 };
            Assert.ThrowsExactly<InvalidOperationException>(() => channel.Receive(out _));
            reply = new() { _value = 5 };
            Assert.ThrowsExactly<InvalidOperationException>(() => channel.Receive(out _));
        }

        Assert.AreSequenceEqual([3, -1, 0, -1, -1, -1, -1, -1, -1, -1],
            fixture.Requests.Where(static request => request._flags == 4).Select(static request => (int)request._value));
    }

    /// <summary>
    /// Pairing passes the worker's native identity; disposal detaches once and later use is rejected, as is use from
    /// another thread.
    /// </summary>
    [TestMethod]
    public void PairingAndDisposalFollowOwnership()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = request => request._operation switch
        {
            NativeMemoryOperation.MessageQueue when request._flags == 0 => new() { _value = 1, _context = 5, _length = 77 },
            NativeMemoryOperation.BackgroundWorker when request._flags == 1 => new() { _value = 1, _context = 71 },
            _ => default,
        };
        using PgMessageChannel channel = PgMessageChannel.Create(4096);
        Assert.IsTrue(PgBackgroundWorker.TryStart(new("worker", "library", "Run") { NotifyProcessId = 311 },
            out PgBackgroundWorkerHandle? worker));
        channel.SetWorker(worker);
        Assert.ThrowsExactly<ArgumentNullException>(() => channel.SetWorker(null!));
        InvalidOperationException? crossThread = null;
        var thread = new Thread(() => crossThread = Record(() => channel.Receive(out _)));
        thread.Start();
        thread.Join();
        Assert.Contains("belongs to the backend thread", Assert.IsInstanceOfType<InvalidOperationException>(crossThread).Message);
        worker.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => channel.SetWorker(worker));
        channel.Dispose();
        channel.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => channel.Send([1]));
        Assert.ThrowsExactly<ObjectDisposedException>(() => channel.Receive(out _));
        Assert.AreEqual(77u, channel.Handle);
        NativeMemoryRequest[] queue = [.. fixture.Requests.Where(static request => request._operation == NativeMemoryOperation.MessageQueue)];
        Assert.AreSequenceEqual([0, 2, 5], queue.Select(static request => request._flags));
        Assert.AreEqual(5, queue[1]._context);
        Assert.AreEqual(71, queue[1]._value);
        Assert.AreEqual(5, queue[2]._context);
    }

    /// <summary>
    /// Latch requests carry the process ID and whole-millisecond timeout, and replies other than true or false fail.
    /// </summary>
    [TestMethod]
    public void LatchRequestsPreserveValues()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = request => new() { _value = request._value == 7 ? 0 : 1 };
        Assert.IsTrue(PgLatch.Set(int.MaxValue));
        Assert.IsFalse(PgLatch.Set(7));
        Assert.IsTrue(PgLatch.Wait());
        Assert.IsTrue(PgLatch.Wait(TimeSpan.Zero));
        Assert.IsFalse(PgLatch.Wait(TimeSpan.FromMilliseconds(7)));
        Assert.IsTrue(PgLatch.Wait(PgWaitEvent.Extension, TimeSpan.FromMilliseconds(8)));
        Assert.IsTrue(fixture.Requests.All(static request => request._operation == NativeMemoryOperation.Latch));
        Assert.AreSequenceEqual([(0, int.MaxValue, 0), (0, 7, 0), (1, -1, 0x07000000), (1, 0, 0x07000000), (1, 7, 0x07000000), (1, 8, 0x07000000)],
            fixture.Requests.Select(static request => (request._flags, (int)request._value, (long)request._data)));
        int before = fixture.Requests.Count;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgLatch.Set(0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgLatch.Set(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgLatch.Wait(TimeSpan.FromTicks(1)));
        Assert.ThrowsExactly<ArgumentException>(() => PgLatch.Wait(default(PgWaitEvent)));
        Assert.ThrowsExactly<ArgumentException>(() => PgLatch.Wait(default, TimeSpan.Zero));
        Assert.HasCount(before, fixture.Requests);
        fixture.Handler = static _ => new() { _value = 2 };
        Assert.ThrowsExactly<InvalidOperationException>(() => PgLatch.Set(1));
        Assert.ThrowsExactly<InvalidOperationException>(() => PgLatch.Wait());
    }

    /// <summary>
    /// Registration sends the name as zero-terminated UTF-8, a wait carries the registered event, and each status
    /// becomes PostgreSQL's SQLSTATE.
    /// </summary>
    [TestMethod]
    public void WaitEventsRegisterByName()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        List<byte[]> names = [];
        fixture.Handler = request =>
        {
            if (request._flags != 2)
            {
                return new() { _value = 1 };
            }

            ReadOnlySpan<byte> name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)request._pointer);
            names.Add([.. name, ((byte*)request._pointer)[name.Length]]);
            return new() { _value = unchecked((nint)0x07000000U) + names.Count };
        };
        Assert.AreEqual(0x07000000U, PgWaitEvent.Extension.Info);
        Assert.AreEqual(0U, default(PgWaitEvent).Info);
        PgWaitEvent hold = PgWaitEvent.RegisterExtension("WorfRestoreHold");
        PgWaitEvent other = PgWaitEvent.RegisterExtension("Attente 🐘");
        Assert.AreEqual(0x07000001U, hold.Info);
        Assert.AreEqual(0x07000002U, other.Info);
        Assert.AreNotEqual(hold, other);
        Assert.AreNotEqual(PgWaitEvent.Extension, hold);
        Assert.IsTrue(PgLatch.Wait(hold, TimeSpan.FromMilliseconds(3)));
        Assert.AreSequenceEqual([.. "WorfRestoreHold\0"u8], names[0]);
        Assert.AreSequenceEqual([.. Encoding.UTF8.GetBytes("Attente 🐘"), (byte)0], names[1]);
        NativeMemoryRequest wait = fixture.Requests[^1];
        Assert.AreEqual((1, 3, 0x07000001), (wait._flags, (int)wait._value, (int)wait._data));

        int before = fixture.Requests.Count;
        Assert.ThrowsExactly<ArgumentNullException>(() => PgWaitEvent.RegisterExtension(null!));
        Assert.ThrowsExactly<ArgumentException>(() => PgWaitEvent.RegisterExtension("a\0b"));
        Assert.ThrowsExactly<EncoderFallbackException>(() => PgWaitEvent.RegisterExtension("\ud800"));
        Assert.HasCount(before, fixture.Requests);

        foreach ((int status, string sqlState, string message) in new[]
        {
            (1, "0A000", "custom wait events need PostgreSQL 17 or later"),
            (2, "55000", "custom wait events cannot be registered while PostgreSQL loads shared_preload_libraries"),
        })
        {
            fixture.Handler = _ => new() { _context = status, _value = 1 };
            PgException error = Assert.ThrowsExactly<PgException>(() => PgWaitEvent.RegisterExtension("x"));
            Assert.AreEqual(sqlState, error.SqlState);
            Assert.AreEqual(message, error.Message);
        }

        fixture.Handler = static _ => new() { _context = 3 };
        Assert.ThrowsExactly<InvalidOperationException>(() => PgWaitEvent.RegisterExtension("x"));
    }

    private static InvalidOperationException? Record(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }
}
