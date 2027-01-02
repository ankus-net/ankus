using System.Collections.Generic;

namespace Ankus.Testing;

/// <summary>
/// Configures a streaming standby that
/// <see cref="PostgresTestCluster.StartStandbyAsync(PostgresTestStandbyOptions?, System.Threading.CancellationToken)"/>
/// starts from a base backup of a running cluster.
/// </summary>
public sealed class PostgresTestStandbyOptions
{
    /// <summary>
    /// Gets the exact TCP port, from 1 through 65535, or null to reserve an automatic port.
    /// </summary>
    public int? Port
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the physical replication slot the standby streams from, or null to stream without one.
    /// </summary>
    /// <remarks>
    /// As <c>pg_basebackup --create-slot</c> does, the harness creates the slot on the primary when the backup starts,
    /// so the primary keeps every WAL segment the standby has yet to receive. The slot must not exist, and it stays on
    /// the primary after the standby is disposed. The name takes lowercase letters, digits and underscores, up to 63.
    /// </remarks>
    public string? SlotName
    {
        get;
        init;
    }

    /// <summary>
    /// Gets whether the standby synchronizes the primary's failover slots, which PostgreSQL 17 and later offer.
    /// </summary>
    /// <remarks>
    /// This sets what the standby needs: <c>sync_replication_slots = on</c>, <c>hot_standby_feedback = on</c>,
    /// <see cref="SlotName"/> as <c>primary_slot_name</c>, and the test database's name in <c>primary_conninfo</c>. The
    /// primary needs <c>wal_level = logical</c> before PostgreSQL 19, and its logical slots need
    /// <c>failover = true</c>. To keep subscribers from getting ahead of the standby, set
    /// <c>synchronized_standby_slots</c> on the primary to the standby's slot. Earlier majors reject the option.
    /// </remarks>
    public bool FailoverSlots
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the <c>application_name</c> the standby's WAL receiver reports, which <c>pg_stat_replication</c> shows and
    /// <c>synchronous_standby_names</c> matches, or null for PostgreSQL's default.
    /// </summary>
    public string? ApplicationName
    {
        get;
        init;
    }

    /// <summary>
    /// Gets settings appended to the standby's <c>postgresql.auto.conf</c> after the primary's settings, which the
    /// backup copies, and the standby's recovery settings. The harness's address, port, socket directory, logging and
    /// archive settings still follow.
    /// </summary>
    public IReadOnlyList<string> PostgreSqlConfiguration
    {
        get;
        init;
    } = [];
}
