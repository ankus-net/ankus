using System.Buffers.Binary;
using System.Text;

namespace Ankus.MessageChannelExtension;

/// <summary>
/// Serves a backend's message channel from a dynamic background worker, as a hub's apply worker serves one spoke.
/// </summary>
/// <remarks>
/// Each message from the backend is a command: <c>E</c> echoes the rest, <c>B</c> sends a message of the given size
/// while the backend may not read, <c>P</c> sends one whole message and then exits partway through a larger one,
/// <c>H</c> stops reading until a row with this worker's process ID appears in <c>channel_release</c>, and <c>X</c>
/// detaches and exits. The worker logs how each wait ended.
/// </remarks>
public static class ChannelWorker
{
    /// <summary>
    /// Gets the bytes of a generated message.
    /// </summary>
    /// <param name="length">The message length.</param>
    /// <returns>The message.</returns>
    public static byte[] Pattern(int length)
    {
        byte[] message = new byte[length];
        for (int index = 0; index < message.Length; index++)
        {
            message[index] = (byte)((index * 31) + 7);
        }

        return message;
    }

    /// <summary>
    /// Runs the worker in the mode the first extra-data byte selects, with the database name after it.
    /// </summary>
    /// <param name="argument">The channel's handle.</param>
    [PgBackgroundWorker]
    public static void Run(nuint argument)
    {
        ReadOnlySpan<byte> extra = PgBackgroundWorker.ExtraData.Span;
        int end = extra[1..].IndexOf((byte)0);
        string database = Encoding.UTF8.GetString(extra.Slice(1, end < 0 ? extra.Length - 1 : end));
        int process = Environment.ProcessId;
        switch (extra[0])
        {
            case (byte)'L':
                // PostgreSQL sets a new process's latch once as it starts.
                PgLatch.Wait(TimeSpan.Zero);
                Log(process, PgLatch.Wait(TimeSpan.FromSeconds(60)) ? "latch woke" : "latch timed out");
                return;
            case (byte)'N':
                PgBackgroundWorker.Wait(TimeSpan.FromMilliseconds(200));
                Log(process, "left without attaching");
                return;
            default:
                PgBackgroundWorker.Connect(database);
                Serve(checked((uint)argument), process);
                return;
        }
    }

    private static void Serve(uint handle, int process)
    {
        if (!PgMessageChannel.TryAttach(handle, out PgMessageChannel? channel))
        {
            Log(process, "found no channel");
            return;
        }

        while (true)
        {
            PgMessageChannelResult result;
            byte[] message;
            try
            {
                result = channel.Receive(out message);
            }
            catch (PgQueryCanceledException)
            {
                if (!Reply(channel, process, Encoding.ASCII.GetBytes("canceled-receive")))
                {
                    return;
                }

                continue;
            }

            if (result == PgMessageChannelResult.Woken)
            {
                // The backend's reads and writes set this latch too; the worker has nothing else to check.
                continue;
            }

            if (result != PgMessageChannelResult.Success)
            {
                Log(process, "receive " + result);
                channel.Dispose();
                return;
            }

            switch (message[0])
            {
                case (byte)'E':
                    if (!Reply(channel, process, message[1..]))
                    {
                        return;
                    }

                    break;
                case (byte)'B':
                    if (!Reply(channel, process, Pattern(BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(1)))))
                    {
                        return;
                    }

                    break;
                case (byte)'P':
                    if (Reply(channel, process, Encoding.ASCII.GetBytes("before-partial")))
                    {
                        PgMessageChannelResult partial = channel.Send(Pattern(BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(1))),
                            TimeSpan.FromMilliseconds(200));
                        // The process exits with the message half sent and the channel still attached.
                        Log(process, "partial send " + partial);
                    }

                    return;
                case (byte)'H':
                    if (!Hold(process))
                    {
                        Log(process, "hold terminated");
                        return;
                    }

                    break;
                default:
                    Log(process, "closed");
                    channel.Dispose();
                    return;
            }
        }
    }

    /// <summary>
    /// Sends a message without a timeout. After a cancellation, the worker checks that another message is refused,
    /// finishes the same one and then reports the cancellation.
    /// </summary>
    private static bool Reply(PgMessageChannel channel, int process, byte[] message)
    {
        bool canceled = false;
        PgMessageChannelResult result;
        try
        {
            result = channel.Send(message);
        }
        catch (PgQueryCanceledException)
        {
            canceled = true;
            string refused = "accepted";
            try
            {
                channel.Send("other"u8);
            }
            catch (InvalidOperationException)
            {
                refused = "refused";
            }

            result = channel.Send(message);
            if (result == PgMessageChannelResult.Success)
            {
                result = channel.Send(Encoding.ASCII.GetBytes("canceled-send|" + refused));
            }
        }

        if (result == PgMessageChannelResult.Success)
        {
            return true;
        }

        Log(process, (canceled ? "send after cancel " : "send ") + result);
        if (result == PgMessageChannelResult.Detached)
        {
            channel.Dispose();
        }

        return false;
    }

    private static bool Hold(int process)
    {
        while (true)
        {
            long released = 0;
            PgBackgroundWorker.RunTransaction(() =>
                released = Spi.Execute("DELETE FROM channel_release WHERE pid = $1", SpiParameter.Create(process)));
            if (released > 0)
            {
                return true;
            }

            if (!PgBackgroundWorker.Wait(TimeSpan.FromMilliseconds(50)))
            {
                return false;
            }
        }
    }

    private static void Log(int process, string text)
        => PgLog.Write(PgLogLevel.Log, "message channel worker " + process + " " + text);
}
