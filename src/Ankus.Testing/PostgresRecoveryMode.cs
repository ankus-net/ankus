namespace Ankus.Testing;

/// <summary>
/// Selects how a cluster started from a <see cref="PostgresTestBackup"/> recovers, by the signal file PostgreSQL finds
/// in its data directory.
/// </summary>
public enum PostgresRecoveryMode
{
    /// <summary>
    /// No signal file. The server replays the WAL the backup or copy holds, as after a crash, stays on the same timeline
    /// and accepts writes. Recovery targets do not apply.
    /// </summary>
    Crash,

    /// <summary>
    /// <c>recovery.signal</c>. The server replays WAL from the source's archive, when it has one, and from the data
    /// directory, up to the end of the WAL or a recovery target, then leaves recovery on a new timeline.
    /// </summary>
    Archive,

    /// <summary>
    /// <c>standby.signal</c>. The server stays in recovery as a hot standby that streams from the backup's source and
    /// reads its archive, until it is promoted or reaches a recovery target.
    /// </summary>
    Standby,
}
