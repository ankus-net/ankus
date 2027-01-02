namespace Ankus;

/// <summary>
/// Describes how a <see cref="PgMessageChannel"/> send or receive ended.
/// </summary>
public enum PgMessageChannelResult
{
    /// <summary>
    /// The whole message was sent or received. The call may have cleared a <see cref="PgLatch.Set"/> wakeup that came
    /// while it waited, so check what such a wakeup signals.
    /// </summary>
    Success,
    /// <summary>
    /// The timeout passed first. Part of a message may already be in the queue, so the next send must pass the same
    /// message.
    /// </summary>
    TimedOut,
    /// <summary>
    /// This process's latch was set before a whole message was ready to receive, as <see cref="PgLatch.Set"/> does to
    /// wake it. Only <see cref="PgMessageChannel.Receive"/> returns this, and the queue also sets the latch as the
    /// other side writes, so check what the wakeup may be for and receive again.
    /// </summary>
    Woken,
    /// <summary>
    /// The other side has detached or exited, or the worker it was waiting for stopped before attaching. A receive
    /// returns every whole message the other side sent before it reports this.
    /// </summary>
    Detached,
    /// <summary>
    /// This background worker has been asked to stop, or the postmaster has exited. Only a background worker gets this
    /// result; a backend ends such waits as PostgreSQL ends its other waits.
    /// </summary>
    Terminated,
}
