namespace Ankus;

/// <summary>
/// Describes how a <see cref="PgMessageChannel"/> send or receive ended.
/// </summary>
public enum PgMessageChannelResult
{
    /// <summary>
    /// The whole message was sent or received.
    /// </summary>
    Success,
    /// <summary>
    /// The timeout passed first. Part of a message may already be in the queue, so the next send must pass the same
    /// message.
    /// </summary>
    TimedOut,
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
