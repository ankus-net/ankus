namespace Ankus.Testing;

/// <summary>
/// Selects what the server does when recovery reaches its target, as <c>recovery_target_action</c> does.
/// </summary>
public enum PostgresRecoveryTargetAction
{
    /// <summary>
    /// Recovery pauses at the target and the server accepts read-only connections. <c>pg_wal_replay_resume()</c> ends
    /// recovery, and the server continues on a new timeline.
    /// </summary>
    Pause,

    /// <summary>
    /// Recovery ends at the target and the server accepts writes on a new timeline.
    /// </summary>
    Promote,

    /// <summary>
    /// The server shuts down at the target, and the cluster is returned stopped, holding its port.
    /// </summary>
    Shutdown,
}
