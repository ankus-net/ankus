using System.Collections.Generic;

namespace Ankus.Testing;

/// <summary>
/// Configures a cluster that <see cref="PostgresTestBackup.StartClusterAsync(PostgresTestRestoreOptions?, System.Threading.CancellationToken)"/>
/// starts from a base backup or a copy of a data directory.
/// </summary>
/// <remarks>
/// The new cluster keeps its source's settings, users, <c>pg_hba.conf</c> lines and TLS files, which the backup holds,
/// and gets its own data directory, socket directory, port and server log. These options choose how it recovers.
/// </remarks>
public sealed class PostgresTestRestoreOptions
{
    /// <summary>
    /// Gets the exact TCP port, from 1 through 65535, or null to reserve an automatic port.
    /// </summary>
    /// <remarks>
    /// Give the source's <see cref="PostgresTestCluster.Port"/> to start the new cluster in the source's place once the
    /// source is stopped. The stopped source's binding of the port passes to the new cluster.
    /// </remarks>
    public int? Port
    {
        get;
        init;
    }

    /// <summary>
    /// Gets how the server recovers, by the signal file it finds. The default, <see cref="PostgresRecoveryMode.Crash"/>,
    /// writes none.
    /// </summary>
    /// <remarks>
    /// The signal files that the backup brought are removed first, so a backup of a standby starts in the chosen mode.
    /// </remarks>
    public PostgresRecoveryMode Recovery
    {
        get;
        init;
    }

    /// <summary>
    /// Gets where recovery stops, or null to replay all the WAL available.
    /// </summary>
    /// <remarks>
    /// A target needs <see cref="PostgresRecoveryMode.Archive"/> or <see cref="PostgresRecoveryMode.Standby"/>, since
    /// PostgreSQL ignores targets in crash recovery. With a target, the start returns once recovery reaches it and the
    /// server has done <see cref="RecoveryTargetAction"/>. Without one, an archive recovery's start returns after
    /// recovery ends.
    /// </remarks>
    public PostgresRecoveryTarget? RecoveryTarget
    {
        get;
        init;
    }

    /// <summary>
    /// Gets what the server does at <see cref="RecoveryTarget"/>, as <c>recovery_target_action</c> does. The default is
    /// <see cref="PostgresRecoveryTargetAction.Pause"/>, as in PostgreSQL.
    /// </summary>
    public PostgresRecoveryTargetAction RecoveryTargetAction
    {
        get;
        init;
    }

    /// <summary>
    /// Gets whether recovery stops just after a transaction, time or location target, as
    /// <c>recovery_target_inclusive</c> does. False stops just before it. The default is true, as in PostgreSQL.
    /// </summary>
    public bool RecoveryTargetInclusive
    {
        get;
        init;
    } = true;

    /// <summary>
    /// Gets the timeline that archive or standby recovery follows, as <c>recovery_target_timeline</c> does:
    /// <c>latest</c>, <c>current</c> or a timeline ID. Null keeps PostgreSQL's default, <c>latest</c>.
    /// </summary>
    public string? RecoveryTargetTimeline
    {
        get;
        init;
    }

    /// <summary>
    /// Gets settings appended to the new cluster's <c>postgresql.auto.conf</c> after the recovery settings that these
    /// options choose. The harness's address, port, socket directory, logging and archive settings still follow.
    /// </summary>
    public IReadOnlyList<string> PostgreSqlConfiguration
    {
        get;
        init;
    } = [];
}
