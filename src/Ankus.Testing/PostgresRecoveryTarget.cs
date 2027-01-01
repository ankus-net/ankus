using System;
using System.Globalization;
using NpgsqlTypes;

namespace Ankus.Testing;

/// <summary>
/// Selects where recovery stops, as one of PostgreSQL's <c>recovery_target</c> settings does.
/// </summary>
/// <remarks>
/// A target applies to <see cref="PostgresRecoveryMode.Archive"/> and <see cref="PostgresRecoveryMode.Standby"/>
/// recovery. <see cref="PostgresTestRestoreOptions.RecoveryTargetInclusive"/> decides whether recovery stops just after
/// a transaction, time or location target or just before it, and
/// <see cref="PostgresTestRestoreOptions.RecoveryTargetAction"/> what the server does there. A target that the WAL
/// never reaches ends recovery with an error, which fails the start.
/// </remarks>
public sealed class PostgresRecoveryTarget
{
    private PostgresRecoveryTarget(string setting, string value)
    {
        Setting = setting;
        Value = value;
    }

    /// <summary>
    /// Gets the target that stops recovery as soon as the restored data is consistent, at the end of the backup, as
    /// <c>recovery_target = 'immediate'</c> does.
    /// </summary>
    public static PostgresRecoveryTarget Immediate { get; } = new("recovery_target", "immediate");

    /// <summary>
    /// Gets the setting that holds the target.
    /// </summary>
    internal string Setting { get; }

    /// <summary>
    /// Gets the setting's value, unquoted.
    /// </summary>
    internal string Value { get; }

    /// <summary>
    /// Stops recovery at a restore point that <c>pg_create_restore_point</c> made, as <c>recovery_target_name</c> does.
    /// </summary>
    /// <param name="name">The restore point's name.</param>
    /// <returns>The target.</returns>
    /// <exception cref="ArgumentException">The name is empty or has a line break.</exception>
    public static PostgresRecoveryTarget RestorePoint(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Contains('\n', StringComparison.Ordinal) || name.Contains('\r', StringComparison.Ordinal))
        {
            throw new ArgumentException("A restore point name must be one line.", nameof(name));
        }

        return new PostgresRecoveryTarget("recovery_target_name", name);
    }

    /// <summary>
    /// Stops recovery at a WAL location, such as one <c>pg_current_wal_lsn()</c> returned, as
    /// <c>recovery_target_lsn</c> does.
    /// </summary>
    /// <param name="location">The location.</param>
    /// <returns>The target.</returns>
    public static PostgresRecoveryTarget Lsn(NpgsqlLogSequenceNumber location)
        => new("recovery_target_lsn", location.ToString());

    /// <summary>
    /// Stops recovery at the first transaction that committed after a time, as <c>recovery_target_time</c> does.
    /// </summary>
    /// <param name="time">The time, compared with commit timestamps.</param>
    /// <returns>The target.</returns>
    public static PostgresRecoveryTarget Time(DateTimeOffset time)
        => new("recovery_target_time", time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff'+00'", CultureInfo.InvariantCulture));

    /// <summary>
    /// Stops recovery at a transaction's commit, as <c>recovery_target_xid</c> does.
    /// </summary>
    /// <param name="id">The transaction ID, such as <c>pg_current_xact_id()</c> returned, whose epoch PostgreSQL ignores.</param>
    /// <returns>The target.</returns>
    public static PostgresRecoveryTarget TransactionId(ulong id)
        => new("recovery_target_xid", id.ToString(CultureInfo.InvariantCulture));
}
