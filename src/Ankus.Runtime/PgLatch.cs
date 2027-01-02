using System;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Wakes PostgreSQL processes through their latches, the flag each process sleeps on and PostgreSQL sets to wake it.
/// </summary>
/// <remarks>
/// A set latch stays set until its process waits, so a wakeup that comes before the wait is not lost. PostgreSQL also
/// sets latches for its own reasons, so a waiting process rechecks whatever it waits for after each wakeup.
/// </remarks>
public static class PgLatch
{
    /// <summary>
    /// Sets the latch of a backend, background worker or other PostgreSQL process, as <c>SetLatch</c> does for
    /// another process's <c>PGPROC</c>.
    /// </summary>
    /// <param name="processId">The process ID, such as one from <c>pg_backend_pid()</c> that the process published in
    /// shared memory.</param>
    /// <returns>Whether a PostgreSQL process with that ID was found.</returns>
    /// <remarks>
    /// The process wakes from <see cref="Wait"/>, and from <see cref="PgMessageChannel.Receive"/> with
    /// <see cref="PgMessageChannelResult.Woken"/> or with a message that arrived at the same time. A
    /// <see cref="PgMessageChannel.Send"/> keeps waiting and clears the wakeup. Backends and background workers are found, including workers without database access. A process that has just
    /// started is found once PostgreSQL has set up its process entry. The process may exit between the lookup and the
    /// wakeup, and another process may reuse its entry; that process sees a wakeup it rechecks and ignores.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="processId"/> is not positive.</exception>
    public static bool Set(int processId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processId);
        return Invoke(0, processId);
    }

    /// <summary>
    /// Waits until this process's latch is set or the timeout passes, in a backend's SQL call or a background worker.
    /// </summary>
    /// <param name="timeout">How long to wait in whole milliseconds; null waits until the latch is set.</param>
    /// <returns>True when the latch was set, or when a background worker has been asked to stop; false when the
    /// timeout passed.</returns>
    /// <remarks>
    /// The wait resets the latch when it finds it set and then processes interrupts, so cancellation and
    /// <c>statement_timeout</c> end it with an exception and termination ends the backend. A wait that times out leaves
    /// the latch alone, so a wakeup that comes just then stays for the next wait. A background worker checks
    /// <see cref="PgBackgroundWorker.CanContinue"/> after it returns. The wait shows as <c>Extension</c> in
    /// <c>pg_stat_activity</c>.
    /// </remarks>
    /// <exception cref="ArgumentException">The timeout is negative, fractional or too long.</exception>
    /// <exception cref="PgQueryCanceledException">PostgreSQL canceled the wait.</exception>
    public static bool Wait(TimeSpan? timeout = null)
        => Invoke(1, NativeBackgroundWorker.WholeUnits(timeout, TimeSpan.TicksPerMillisecond, nameof(timeout)));

    private static bool Invoke(int operation, int value)
    {
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.Latch,
            _flags = operation,
            _value = value,
        };
        NativeMemoryContext.Invoke(ref request, out NativeMemoryResult result);
        return result._value switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidOperationException("PostgreSQL returned an invalid latch result."),
        };
    }
}
