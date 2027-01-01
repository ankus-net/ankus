using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Ankus.Postgres;

namespace Ankus.MessageChannelExtension;

/// <summary>
/// Runs a backend's side of a message channel to a dynamic worker it starts, keeping the channel between SQL calls as a
/// hub backend keeps one per connection.
/// </summary>
public static unsafe class ChannelFunctions
{
    private static PgMessageChannel? s_channel;

    /// <summary>
    /// Creates a channel, starts a worker that attaches to it and pairs the two.
    /// </summary>
    /// <param name="capacity">The bytes each queue takes in shared memory.</param>
    /// <param name="mode">The worker's mode: <c>serve</c> answers commands, <c>leave</c> exits without attaching
    /// and <c>unpaired</c> serves without notifying this backend, which pairing rejects.</param>
    /// <returns>The worker's process ID.</returns>
    [PgFunction(Name = "channel_start")]
    public static int Start(int capacity, string mode)
    {
        if (s_channel is not null)
        {
            throw new InvalidOperationException("This backend already has a channel.");
        }

        byte code = mode switch
        {
            "serve" or "unpaired" => (byte)'S',
            "leave" => (byte)'N',
            _ => throw new ArgumentException("Unknown worker mode.", nameof(mode)),
        };
        PgMessageChannel channel = PgMessageChannel.Create(capacity);
        try
        {
            using PgBackgroundWorkerHandle worker = StartWorker(code, channel.Handle, mode != "unpaired");
            channel.SetWorker(worker);
            PgBackgroundWorkerState state = worker.WaitForStartup();
            s_channel = channel;
            return state.ProcessId ?? 0;
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets the channel's dynamic shared memory handle.
    /// </summary>
    /// <returns>The handle.</returns>
    [PgFunction(Name = "channel_handle")]
    public static long Handle() => Channel.Handle;

    /// <summary>
    /// Sends one message to the worker.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="timeout">The timeout in milliseconds, or null to wait until it is sent.</param>
    /// <returns>The result's name.</returns>
    [PgFunction(Name = "channel_send")]
    public static string Send(byte[] message, int? timeout)
        => Channel.Send(message, Timeout(timeout)).ToString();

    /// <summary>
    /// Receives one message from the worker, receiving again after each latch wakeup until the timeout passes.
    /// </summary>
    /// <param name="timeout">The timeout in milliseconds, or null to wait for a message.</param>
    /// <returns>The result's name, then the message's length and SHA-256 hash when one arrived.</returns>
    [PgFunction(Name = "channel_receive")]
    public static string Receive(int? timeout)
    {
        long deadline = Stopwatch.GetTimestamp() + (timeout ?? 0) * Stopwatch.Frequency / 1000;
        int? remaining = timeout;
        while (true)
        {
            string result = ReceiveOnce(remaining);
            if (result != nameof(PgMessageChannelResult.Woken))
            {
                return result;
            }

            if (timeout is not null)
            {
                remaining = (int)Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
            }
        }
    }

    /// <summary>
    /// Receives once from the worker, which a latch wakeup ends with <c>Woken</c>.
    /// </summary>
    /// <param name="timeout">The timeout in milliseconds, or null to wait for a message or a wakeup.</param>
    /// <returns>The result's name, then the message's length and SHA-256 hash when one arrived.</returns>
    [PgFunction(Name = "channel_receive_once")]
    public static string ReceiveOnce(int? timeout)
    {
        PgMessageChannelResult result = Channel.Receive(out byte[] message, Timeout(timeout));
        return result == PgMessageChannelResult.Success ? Describe(message) : result.ToString();
    }

    /// <summary>
    /// Receives from the worker until a row with the key appears in <c>latch_signals</c>, checking for it before every
    /// receive, as a process that waits for messages and <c>PgLatch.Set</c> wakeups together must.
    /// </summary>
    /// <param name="key">The key to wait for.</param>
    /// <returns>Each receive's result followed by a semicolon, and then whether this backend's latch was still set.</returns>
    [PgFunction(Name = "channel_receive_until_signal")]
    public static string ReceiveUntilSignal(string key)
    {
        StringBuilder results = new();
        while (!Signaled(key))
        {
            PgMessageChannelResult result = Channel.Receive(out byte[] message);
            results.Append(result == PgMessageChannelResult.Success ? Describe(message) : result.ToString()).Append(';');
            if (result is not (PgMessageChannelResult.Success or PgMessageChannelResult.Woken))
            {
                break;
            }
        }

        return results.Append(PgLatch.Wait(TimeSpan.Zero) ? "latch set" : "latch clear").ToString();
    }

    /// <summary>
    /// Clears this backend's latch, waits once with a timeout to receive, to send or on the latch, and then reports
    /// whether the latch is set.
    /// </summary>
    /// <param name="wait"><c>receive</c>, <c>send</c> or <c>latch</c>.</param>
    /// <param name="timeout">The timeout in milliseconds.</param>
    /// <param name="message">The message to send.</param>
    /// <returns>The wait's result, then <c>kept</c> when the latch is still set or <c>clear</c>.</returns>
    [PgFunction(Name = "latch_timed_wait")]
    public static string TimedWait(string wait, int timeout, byte[] message)
    {
        _ = PgLatch.Wait(TimeSpan.Zero);
        TimeSpan limit = TimeSpan.FromMilliseconds(timeout);
        string result = wait switch
        {
            "receive" => Channel.Receive(out _, limit).ToString(),
            "send" => Channel.Send(message, limit).ToString(),
            "latch" => PgLatch.Wait(limit).ToString(),
            _ => throw new ArgumentException("Unknown wait.", nameof(wait)),
        };
        return result + "|" + (PgLatch.Wait(TimeSpan.Zero) ? "kept" : "clear");
    }

    /// <summary>
    /// Disposes the channel, which detaches this backend.
    /// </summary>
    [PgFunction(Name = "channel_close")]
    public static void Close()
    {
        Channel.Dispose();
        s_channel = null;
    }

    /// <summary>
    /// Attaches to another backend's channel as its other side and detaches again.
    /// </summary>
    /// <param name="handle">The channel's handle.</param>
    /// <returns>Whether the channel's segment still existed.</returns>
    [PgFunction(Name = "channel_try_attach")]
    public static bool TryAttach(long handle)
    {
        if (!PgMessageChannel.TryAttach(checked((uint)handle), out PgMessageChannel? channel))
        {
            return false;
        }

        channel.Dispose();
        return true;
    }

    /// <summary>
    /// Gets whether a dynamic shared memory segment exists, by attaching to it and detaching again.
    /// </summary>
    /// <param name="handle">The segment's handle, which this backend must not have attached.</param>
    /// <returns>Whether the segment exists.</returns>
    [PgFunction(Name = "channel_segment_exists")]
    public static bool SegmentExists(long handle)
    {
        dsm_segment* segment = NativeMethods.dsm_attach(checked((uint)handle));
        if (segment == null)
        {
            return false;
        }

        NativeMethods.dsm_detach(segment);
        return true;
    }

    /// <summary>
    /// Starts a worker without database access, which is outside PostgreSQL's process array, and sets its latch by
    /// process ID until it exits. The worker shares nothing with this backend, so only these wakeups set its latch.
    /// </summary>
    /// <returns>Whether a lookup found the worker's process, the worker's final status and its process ID.</returns>
    [PgFunction(Name = "latch_wake_worker")]
    public static string WakeWorker()
    {
        using PgBackgroundWorkerHandle worker = StartWorker((byte)'L', 0, notify: true);
        PgBackgroundWorkerState state = worker.WaitForStartup();
        int process = state.ProcessId ?? throw new InvalidOperationException("The latch worker did not start.");
        bool found = false;
        // The worker's process has an ID before it has a PGPROC, and it clears its latch once before it waits, so the
        // wakeup is repeated until it exits.
        while (state.Status is PgBackgroundWorkerStatus.Started or PgBackgroundWorkerStatus.NotYetStarted)
        {
            found |= PgLatch.Set(process);
            PgLatch.Wait(TimeSpan.FromMilliseconds(100));
            state = worker.GetState();
        }

        return found + "|" + state.Status + "|" + process;
    }

    /// <summary>
    /// Sets another process's latch.
    /// </summary>
    /// <param name="process">The process ID.</param>
    /// <returns>Whether the process was found.</returns>
    [PgFunction(Name = "latch_set")]
    public static bool SetLatch(int process) => PgLatch.Set(process);

    /// <summary>
    /// Waits as a long poll does: until a row with the key appears in <c>latch_signals</c>, rechecking after each
    /// latch wakeup.
    /// </summary>
    /// <param name="key">The key to wait for.</param>
    /// <param name="timeout">The timeout in milliseconds.</param>
    /// <returns>Whether the key appeared before the timeout.</returns>
    [PgFunction(Name = "latch_poll")]
    public static bool Poll(string key, int timeout)
    {
        long deadline = Stopwatch.GetTimestamp() + timeout * Stopwatch.Frequency / 1000;
        while (true)
        {
            if (Signaled(key))
            {
                return true;
            }

            long remaining = (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (remaining <= 0)
            {
                return false;
            }

            PgLatch.Wait(TimeSpan.FromMilliseconds(remaining));
        }
    }

    /// <summary>
    /// Waits once on this backend's latch.
    /// </summary>
    /// <param name="timeout">The timeout in milliseconds, or null to wait until the latch is set.</param>
    /// <returns>Whether the latch was set.</returns>
    [PgFunction(Name = "latch_wait")]
    public static bool WaitLatch(int? timeout) => PgLatch.Wait(Timeout(timeout));

    /// <summary>
    /// Describes a received message by its length and SHA-256 hash.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>The description.</returns>
    internal static string Describe(byte[] message)
        => "Success|" + message.Length + "|" + Convert.ToHexStringLower(SHA256.HashData(message));

    private static PgMessageChannel Channel => s_channel ?? throw new InvalidOperationException("This backend has no channel.");

    private static bool Signaled(string key)
        => Spi.ExecuteScalar<bool>("SELECT EXISTS(SELECT FROM latch_signals WHERE key = $1)", SpiParameter.Create(key));

    private static TimeSpan? Timeout(int? milliseconds) => milliseconds is int value ? TimeSpan.FromMilliseconds(value) : null;

    private static PgBackgroundWorkerHandle StartWorker(byte mode, uint handle, bool notify)
    {
        string database = Spi.ExecuteScalar<string>("SELECT current_database()::text");
        byte[] extra = new byte[1 + Encoding.UTF8.GetByteCount(database)];
        extra[0] = mode;
        Encoding.UTF8.GetBytes(database, extra.AsSpan(1));
        if (!PgBackgroundWorker.TryStart(new("Ankus message channel worker", "Ankus.MessageChannelExtension", nameof(ChannelWorker.Run))
        {
            Type = "ankus message channel worker",
            DatabaseAccess = mode == 'S',
            Argument = handle,
            ExtraData = extra,
            NotifyProcessId = notify ? Environment.ProcessId : 0,
        }, out PgBackgroundWorkerHandle? worker))
        {
            throw new InvalidOperationException("No background-worker slot was available.");
        }

        return worker;
    }
}
