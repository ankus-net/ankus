using System;
using System.Diagnostics.CodeAnalysis;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Passes messages both ways between two processes through PostgreSQL shared memory message queues (<c>shm_mq</c>)
/// in a dynamic shared memory segment, as parallel query and <c>pg_background</c> do.
/// </summary>
/// <remarks>
/// The segment holds one queue in each direction. The creating process sends on one and receives on the other, and the
/// one process that attaches through <see cref="Handle"/> does the reverse. A message may be larger than a queue; it
/// passes through in pieces while the other side reads. The channel belongs to the process and thread that created or
/// attached it and lasts until it is disposed or the process exits, across transactions and SQL calls. PostgreSQL removes the segment when both sides
/// have detached. Sends and receives wait on this process's latch, so cancellation, <c>statement_timeout</c> and
/// termination end them; a background worker that is asked to stop gets
/// <see cref="PgMessageChannelResult.Terminated"/>.
/// </remarks>
public sealed unsafe class PgMessageChannel : IDisposable
{
    private const int MaxMessageLength = 0x3FFFFFFF;

    private readonly int _thread = Environment.CurrentManagedThreadId;

    private nint _id;

    private byte[]? _pending;

    private PgMessageChannel(nint id, uint handle)
    {
        _id = id;
        Handle = handle;
    }

    /// <summary>
    /// Gets the dynamic shared memory handle that the other process passes to <see cref="Attach(uint)"/>, such as
    /// through <see cref="PgBackgroundWorkerOptions.Argument"/>.
    /// </summary>
    public uint Handle { get; }

    /// <summary>
    /// Creates a segment with one queue in each direction and attaches this process as its creator.
    /// </summary>
    /// <param name="capacity">The bytes each queue takes in shared memory, which PostgreSQL rounds down to its
    /// alignment. Each message uses its length plus eight bytes of the ring as it passes through.</param>
    /// <returns>The channel, with no other side yet.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is below PostgreSQL's minimum.</exception>
    /// <exception cref="PgException">PostgreSQL could not create the segment.</exception>
    public static PgMessageChannel Create(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.MessageQueue,
            _flags = 0,
            _length = (nuint)capacity,
        };
        NativeMemoryContext.Invoke(ref request, out NativeMemoryResult result);
        if (result._value == -1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity,
                $"A message queue needs at least {result._length} bytes.");
        }

        return Created(result);
    }

    /// <summary>
    /// Attaches this process as the other side of a channel another process created.
    /// </summary>
    /// <param name="handle">The creator's <see cref="Handle"/>.</param>
    /// <returns>The attached channel.</returns>
    /// <exception cref="InvalidOperationException">The segment no longer exists, because its creator has detached or
    /// exited.</exception>
    /// <exception cref="PgException">This process already has the segment attached, the segment is not a message
    /// channel, or another process attached first.</exception>
    public static PgMessageChannel Attach(uint handle)
    {
        if (!TryAttach(handle, out PgMessageChannel? channel))
        {
            throw new InvalidOperationException("The message channel's segment no longer exists.");
        }

        return channel;
    }

    /// <summary>
    /// Attaches this process as the other side of a channel another process created, if its segment still exists.
    /// </summary>
    /// <param name="handle">The creator's <see cref="Handle"/>.</param>
    /// <param name="channel">The attached channel, or null when the segment no longer exists.</param>
    /// <returns>Whether the channel was attached.</returns>
    /// <exception cref="PgException">This process already has the segment attached, the segment is not a message
    /// channel, or another process attached first.</exception>
    public static bool TryAttach(uint handle, [NotNullWhen(true)] out PgMessageChannel? channel)
    {
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.MessageQueue,
            _flags = 1,
            _value = (nint)handle,
        };
        NativeMemoryContext.Invoke(ref request, out NativeMemoryResult result);
        channel = result._value == 1 ? Created(result) : null;
        return channel is not null;
    }

    /// <summary>
    /// Records the dynamic worker that will attach as the other side, so this side's waits end with
    /// <see cref="PgMessageChannelResult.Detached"/> if the worker fails to start or stops before attaching.
    /// </summary>
    /// <param name="worker">The worker's handle, from the same SQL call that started it. The worker must have been
    /// started with <see cref="PgBackgroundWorkerOptions.NotifyProcessId"/> set to this backend's process ID.</param>
    /// <remarks>
    /// The channel keeps what it needs from the handle, so it goes on watching the worker after the handle is released
    /// at the end of the SQL call.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="worker"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The channel or the handle has been disposed.</exception>
    /// <exception cref="PgException">The worker does not notify this backend, or the channel or worker is already
    /// paired.</exception>
    public void SetWorker(PgBackgroundWorkerHandle worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.MessageQueue,
            _flags = 2,
            _context = Id,
            _value = worker.Lease.Identity,
        };
        NativeMemoryContext.Invoke(ref request, out _);
    }

    /// <summary>
    /// Sends one message, waiting while the outgoing queue is full.
    /// </summary>
    /// <param name="message">The message, which may be empty or larger than the queue.</param>
    /// <param name="timeout">How long to wait in whole milliseconds; null waits until the message is sent, and zero
    /// sends only what fits now.</param>
    /// <returns>How the send ended.</returns>
    /// <remarks>
    /// After <see cref="PgMessageChannelResult.TimedOut"/>, <see cref="PgMessageChannelResult.Terminated"/> or an
    /// exception such as a cancellation, part of the message may already be in the queue, and the next send must pass
    /// the same bytes to finish it. Sending a different message first throws <see cref="InvalidOperationException"/>.
    /// A send keeps waiting when this process's latch is set and clears the wakeup, so after a send, check anything
    /// that <see cref="PgLatch.Set"/> may have signaled.
    /// </remarks>
    /// <exception cref="ArgumentException">The message is longer than PostgreSQL's 1 GB allocation limit, or the
    /// timeout is negative, fractional or too long.</exception>
    /// <exception cref="InvalidOperationException">An unfinished message is waiting to be sent again.</exception>
    /// <exception cref="PgQueryCanceledException">PostgreSQL canceled the wait.</exception>
    public PgMessageChannelResult Send(ReadOnlySpan<byte> message, TimeSpan? timeout = null)
    {
        nint id = Id;
        if (message.Length > MaxMessageLength)
        {
            throw new ArgumentException("A message can be at most 1 GB minus one byte.", nameof(message));
        }

        int milliseconds = NativeBackgroundWorker.WholeUnits(timeout, TimeSpan.TicksPerMillisecond, nameof(timeout));
        if (_pending is not null && !message.SequenceEqual(_pending))
        {
            throw new InvalidOperationException(
                "An earlier send of another message did not finish; send the same message again to complete it.");
        }

        PgMessageChannelResult outcome = PgMessageChannelResult.TimedOut;
        try
        {
            fixed (byte* data = message)
            {
                NativeMemoryRequest request = new()
                {
                    _operation = NativeMemoryOperation.MessageQueue,
                    _flags = 3,
                    _context = id,
                    _data = (nint)data,
                    _length = (nuint)message.Length,
                    _value = milliseconds,
                };
                NativeMemoryContext.Invoke(ref request, out NativeMemoryResult result);
                outcome = Outcome(result._value, receiving: false);
            }

            return outcome;
        }
        finally
        {
            if (outcome is PgMessageChannelResult.Success or PgMessageChannelResult.Detached)
            {
                _pending = null;
            }
            else
            {
                _pending ??= message.ToArray();
            }
        }
    }

    /// <summary>
    /// Receives the next message, waiting until one arrives or this process's latch is set.
    /// </summary>
    /// <param name="message">A copy of the received message, or an empty array when none was received.</param>
    /// <param name="timeout">How long to wait in whole milliseconds; null waits for a message or a wakeup, and zero
    /// only checks.</param>
    /// <returns>How the receive ended.</returns>
    /// <remarks>
    /// <see cref="PgMessageChannelResult.Woken"/> means the latch was set and no whole message was ready, so a process
    /// can wait for a message and a <see cref="PgLatch.Set"/> wakeup together. The receive clears the latch each time its
    /// wait finds it set, and then it may return a message, <see cref="PgMessageChannelResult.Detached"/> or
    /// <see cref="PgMessageChannelResult.Terminated"/> as well as <see cref="PgMessageChannelResult.Woken"/>. A message
    /// that arrives as another process sets the latch is returned with <see cref="PgMessageChannelResult.Success"/>, and
    /// that wakeup is gone. So check what a wakeup may be for after every receive, as after every send. The queue sets
    /// the latch too, as the other side writes the pieces of a long message and reads what this side sent. A receive
    /// that returns <see cref="PgMessageChannelResult.TimedOut"/> leaves the latch as it was.
    /// </remarks>
    /// <exception cref="ArgumentException">The timeout is negative, fractional or too long.</exception>
    /// <exception cref="PgQueryCanceledException">PostgreSQL canceled the wait.</exception>
    public PgMessageChannelResult Receive(out byte[] message, TimeSpan? timeout = null)
    {
        nint id = Id;
        int milliseconds = NativeBackgroundWorker.WholeUnits(timeout, TimeSpan.TicksPerMillisecond, nameof(timeout));
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.MessageQueue,
            _flags = 4,
            _context = id,
            _value = milliseconds,
        };
        NativeMemoryContext.Invoke(ref request, out NativeMemoryResult result);
        PgMessageChannelResult outcome = Outcome(result._value, receiving: true);
        if (outcome != PgMessageChannelResult.Success || result._length == 0)
        {
            message = [];
            return outcome;
        }

        if (result._data == 0 || result._length > MaxMessageLength)
        {
            throw new InvalidOperationException("PostgreSQL returned an invalid message.");
        }

        message = new ReadOnlySpan<byte>((void*)result._data, (int)result._length).ToArray();
        return outcome;
    }

    /// <summary>
    /// Detaches this process from both queues and the segment, which wakes the other side.
    /// </summary>
    public void Dispose()
    {
        if (_id == 0)
        {
            return;
        }

        NativeMemoryRequest request = new() { _operation = NativeMemoryOperation.MessageQueue, _flags = 5, _context = Id };
        _id = 0;
        _pending = null;
        NativeMemoryContext.Invoke(ref request, out _);
    }

    private nint Id
    {
        get
        {
            ObjectDisposedException.ThrowIf(_id == 0, this);
            if (Environment.CurrentManagedThreadId != _thread)
            {
                throw new InvalidOperationException("A message channel belongs to the backend thread that created or attached it.");
            }

            return _id;
        }
    }

    private static PgMessageChannel Created(NativeMemoryResult result)
    {
        if (result._context <= 0 || result._length > uint.MaxValue)
        {
            throw new InvalidOperationException("PostgreSQL returned an invalid message channel.");
        }

        return new PgMessageChannel(result._context, (uint)result._length);
    }

    private static PgMessageChannelResult Outcome(nint value, bool receiving) => value switch
    {
        0 => PgMessageChannelResult.Success,
        1 => PgMessageChannelResult.TimedOut,
        2 => PgMessageChannelResult.Detached,
        3 => PgMessageChannelResult.Terminated,
        4 when receiving => PgMessageChannelResult.Woken,
        _ => throw new InvalidOperationException("PostgreSQL returned an invalid message channel result."),
    };
}
