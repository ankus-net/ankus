using Ankus.Testing;
using Npgsql;
using NpgsqlTypes;
using static Ankus.IntegrationTests.RecoverySql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Starts streaming standbys of running clusters, with physical and failover slots, and promotes them.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterStandbyTests(TestContext context)
{
    /// <summary>
    /// A standby streams from the physical slot its base backup created, with the primary's password, replays the
    /// primary's writes read-only, and after promotion writes on a new timeline while the primary keeps its own. The
    /// slot outlives the standby, and a second standby cannot create it again.
    /// </summary>
    [TestMethod]
    public async Task StandbysStreamFromTheirSlotsAndPromote()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster primary = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = defaults.PostgreSqlConfiguration,
            HostBasedAuthentication = ["host all reader 127.0.0.1/32 scram-sha-256"],
        }, token);
        await using NpgsqlConnection source = await primary.OpenConnectionAsync(token);
        await ExecuteAsync(source, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1);", token);
        PostgresTestCluster standby = await primary.StartStandbyAsync(new PostgresTestStandbyOptions
        {
            SlotName = "ankus_standby",
            ApplicationName = "ankus_standby",
        }, token);
        await using (standby)
        {
            Assert.AreNotEqual(primary.Port, standby.Port);
            Assert.IsTrue(File.Exists(Path.Join(standby.DataDirectory, "standby.signal")));
            await WaitForAsync(source,
                "SELECT EXISTS (SELECT FROM pg_stat_replication WHERE application_name = 'ankus_standby' AND state = 'streaming')", token);
            Assert.AreEqual("physical|true", await ScalarAsync<string>(source,
                "SELECT slot_type || '|' || active FROM pg_replication_slots WHERE slot_name = 'ankus_standby'", token));
            await using NpgsqlConnection replica = await standby.OpenConnectionAsync(token);
            Assert.IsTrue(await ScalarAsync<bool>(replica, "SELECT pg_is_in_recovery()", token));
            Assert.AreEqual("streaming|ankus_standby", await ScalarAsync<string>(replica,
                "SELECT status || '|' || slot_name FROM pg_stat_wal_receiver", token));
            Assert.AreEqual("1", await ScalarAsync<string>(replica, Rows, token));
            PostgresException readOnly = await Assert.ThrowsExactlyAsync<PostgresException>(
                () => ExecuteAsync(replica, "INSERT INTO kept VALUES (10)", token));
            Assert.AreEqual(PostgresErrorCodes.ReadOnlySqlTransaction, readOnly.SqlState);

            await ExecuteAsync(source, "INSERT INTO kept VALUES (2)", token);
            NpgsqlLogSequenceNumber written = await ScalarAsync<NpgsqlLogSequenceNumber>(source, "SELECT pg_current_wal_insert_lsn()", token);
            await WaitForAsync(replica, $"SELECT pg_last_wal_replay_lsn() >= '{written}'::pg_lsn", token);
            Assert.AreEqual("1,2", await ScalarAsync<string>(replica, Rows, token));

            await standby.PromoteAsync(token);
            Assert.IsFalse(await ScalarAsync<bool>(replica, "SELECT pg_is_in_recovery()", token));
            Assert.AreEqual("00000002", await ScalarAsync<string>(replica, Timeline, token));
            await ExecuteAsync(replica, "INSERT INTO kept VALUES (3)", token);
            Assert.AreEqual("1,2,3", await ScalarAsync<string>(replica, Rows, token));
            Assert.AreEqual("1,2", await ScalarAsync<string>(source, Rows, token));
            Assert.AreEqual("00000001", await ScalarAsync<string>(source, Timeline, token));
            InvalidOperationException promoted = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => standby.PromoteAsync(token));
            Assert.Contains("server is not in standby mode", promoted.Message);
        }

        Assert.IsFalse(Directory.Exists(standby.DataDirectory));
        await WaitForAsync(source, "SELECT NOT active FROM pg_replication_slots WHERE slot_name = 'ankus_standby'", token);
        InvalidOperationException duplicate = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => primary.StartStandbyAsync(new PostgresTestStandbyOptions { SlotName = "ankus_standby" }, token));
        Assert.Contains("replication slot \"ankus_standby\" already exists", duplicate.Message);
        Assert.IsEmpty(Directory.GetDirectories(Path.GetDirectoryName(primary.DataDirectory)!, Path.GetFileName(primary.DataDirectory) + ".backup-*"));
    }

    /// <summary>
    /// A cluster started from a base backup in standby mode restores the segments its source archived since the backup,
    /// then streams from the source without a slot.
    /// </summary>
    [TestMethod]
    public async Task BackupsStartAsStandbysOfTheirSource()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster primary = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = defaults.PostgreSqlConfiguration,
            ArchiveWal = true,
        }, token);
        await using NpgsqlConnection source = await primary.OpenConnectionAsync(token);
        await ExecuteAsync(source, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1);", token);
        await using PostgresTestBackup backup = await primary.CreateBaseBackupAsync(token);
        await ExecuteAsync(source, "INSERT INTO kept VALUES (2)", token);
        await SwitchAndArchiveAsync(source, token);
        await using PostgresTestCluster standby = await backup.StartClusterAsync(
            new PostgresTestRestoreOptions { Recovery = PostgresRecoveryMode.Standby }, token);
        await using NpgsqlConnection replica = await standby.OpenConnectionAsync(token);
        Assert.IsTrue(await ScalarAsync<bool>(replica, "SELECT pg_is_in_recovery()", token));
        string restore = OperatingSystem.IsWindows()
            ? $"copy /Y \"{primary.WalArchiveDirectory}\\%f\" \"%p\""
            : $"cp '{primary.WalArchiveDirectory}'/%f %p";
        Assert.AreEqual(restore, await ScalarAsync<string>(replica, "SHOW restore_command", token));
        await ExecuteAsync(source, "INSERT INTO kept VALUES (3)", token);
        NpgsqlLogSequenceNumber written = await ScalarAsync<NpgsqlLogSequenceNumber>(source, "SELECT pg_current_wal_insert_lsn()", token);
        await WaitForAsync(replica, $"SELECT pg_last_wal_replay_lsn() >= '{written}'::pg_lsn", token);
        Assert.AreEqual("1,2,3", await ScalarAsync<string>(replica, Rows, token));
        await WaitForAsync(replica, "SELECT EXISTS (SELECT FROM pg_stat_wal_receiver WHERE status = 'streaming' AND slot_name IS NULL)", token);
        Assert.Contains("restored log file", standby.ReadServerLog());
    }

    /// <summary>
    /// On PostgreSQL 17 and later, a standby with failover slots synchronizes the primary's failover slot, which is
    /// usable after promotion. Earlier majors reject the option.
    /// </summary>
    [TestMethod]
    public async Task StandbysSynchronizeFailoverSlots()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        int major = defaults.Installation!.Version.Major;
        var options = new PostgresTestStandbyOptions { SlotName = "ankus_standby", FailoverSlots = true };
        if (major < 17)
        {
            NotSupportedException unsupported = await Assert.ThrowsExactlyAsync<NotSupportedException>(
                () => PostgresFixture.Cluster.StartStandbyAsync(options, token));
            Assert.AreEqual($"Failover slots need PostgreSQL 17 or later; this cluster runs PostgreSQL {major}.", unsupported.Message);
            return;
        }

        await using PostgresTestCluster primary = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, "wal_level = logical"],
        }, token);
        await using NpgsqlConnection source = await primary.OpenConnectionAsync(token);
        await ExecuteAsync(source, "CREATE TABLE kept (id integer)", token);
        await using PostgresTestCluster standby = await primary.StartStandbyAsync(options, token);
        await ExecuteAsync(source, "SELECT pg_create_logical_replication_slot('ankus_failover', 'pgoutput', false, false, true)", token);
        await ExecuteAsync(source, "ALTER SYSTEM SET synchronized_standby_slots = 'ankus_standby'", token);
        await ExecuteAsync(source, "SELECT pg_reload_conf()", token);
        await using NpgsqlConnection replica = await standby.OpenConnectionAsync(token);
        Assert.AreEqual("on|on|ankus_standby", await ScalarAsync<string>(replica,
            "SELECT current_setting('sync_replication_slots') || '|' || current_setting('hot_standby_feedback') || '|' || current_setting('primary_slot_name')", token));
        Assert.EndsWith(" dbname='" + defaults.DatabaseName + "'", await ScalarAsync<string>(replica, "SHOW primary_conninfo", token));
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            while (!await ScalarAsync<bool>(replica,
                "SELECT EXISTS (SELECT FROM pg_replication_slots WHERE slot_name = 'ankus_failover' AND synced AND failover AND NOT temporary)", limit.Token))
            {
                await ExecuteAsync(source, "SELECT pg_log_standby_snapshot()", limit.Token);
                await Task.Delay(200, limit.Token);
            }
        }

        PostgresException synced = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => ExecuteAsync(replica, "SELECT pg_replication_slot_advance('ankus_failover', pg_last_wal_replay_lsn())", token));
        Assert.AreEqual(PostgresErrorCodes.ObjectNotInPrerequisiteState, synced.SqlState);
        await standby.PromoteAsync(token);
        await ExecuteAsync(replica, "INSERT INTO kept VALUES (1)", token);
        Assert.AreEqual("ankus_failover", await ScalarAsync<string>(replica,
            "SELECT slot_name::text FROM pg_replication_slot_advance('ankus_failover', pg_current_wal_lsn())", token));
    }

    /// <summary>
    /// Standby settings are checked before a backup starts, and promotion needs a server in recovery.
    /// </summary>
    [TestMethod]
    public async Task StandbyOptionsAreValidated()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestCluster cluster = PostgresFixture.Cluster;
        foreach (string name in new[] { string.Empty, "Upper", "has-dash", new('a', 64) })
        {
            ArgumentException invalid = await Assert.ThrowsExactlyAsync<ArgumentException>(
                () => cluster.StartStandbyAsync(new PostgresTestStandbyOptions { SlotName = name }, token));
            Assert.StartsWith($"Replication slot name '{name}' must be 1 to 63 lowercase letters, digits and underscores.", invalid.Message);
        }

        ArgumentException unnamed = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => cluster.StartStandbyAsync(new PostgresTestStandbyOptions { FailoverSlots = true }, token));
        Assert.StartsWith("Failover slots need SlotName", unnamed.Message);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => cluster.StartStandbyAsync(new PostgresTestStandbyOptions { Port = 65536 }, token));
        InvalidOperationException primary = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cluster.PromoteAsync(token));
        Assert.Contains("server is not in standby mode", primary.Message);
    }
}
