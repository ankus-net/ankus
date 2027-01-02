using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Ankus.Testing;
using Npgsql;
using NpgsqlTypes;
using static Ankus.IntegrationTests.RecoverySql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Starts clusters from base backups and copies of stopped data directories, with each recovery mode and target.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterBackupTests(TestContext context)
{
    private const string Rules = "host all reader 127.0.0.1/32 scram-sha-256";

    /// <summary>
    /// A cluster started from a base backup has the rows the backup saw, on its own port, data directory, log and
    /// password file, with the source's users and <c>pg_hba.conf</c> lines. Crash recovery stays on the source's
    /// timeline. The same backup starts again in archive recovery, which ends on a new timeline, and disposal of each
    /// cluster and of the backup removes its data.
    /// </summary>
    [TestMethod]
    public async Task BaseBackupsStartClustersOnNewPorts()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster source = await PostgresTestCluster.StartAsync(Configure(defaults, [Rules]), token);
        await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, """
                CREATE ROLE reader LOGIN PASSWORD 'reader-secret';
                CREATE ROLE outsider LOGIN PASSWORD 'outsider-secret';
                CREATE TABLE kept (id integer);
                INSERT INTO kept VALUES (1), (2);
                """, token);
        }

        PostgresTestBackup backup = await source.CreateBaseBackupAsync(token);
        await using (backup)
        {
            Assert.IsTrue(backup.IsBaseBackup);
            Assert.AreSame(source.Installation, backup.Installation);
            Assert.StartsWith(source.DataDirectory + ".backup-", backup.DataDirectory);
            Assert.IsTrue(File.Exists(Path.Join(backup.DataDirectory, "backup_label")));
            await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
            {
                await ExecuteAsync(connection, "INSERT INTO kept VALUES (3)", token);
            }

            PostgresTestCluster restored = await backup.StartClusterAsync(cancellationToken: token);
            await using (restored)
            {
                Assert.AreNotEqual(source.Port, restored.Port);
                Assert.AreNotEqual(source.DataDirectory, restored.DataDirectory);
                Assert.AreNotEqual(source.LogFilePath, restored.LogFilePath);
                Assert.AreEqual(source.Password, restored.Password);
                await using NpgsqlConnection connection = await restored.OpenConnectionAsync(token);
                Assert.AreEqual("1,2", await ScalarAsync<string>(connection, Rows, token));
                Assert.AreEqual(restored.Port.ToString(CultureInfo.InvariantCulture), await ScalarAsync<string>(connection, "SHOW port", token));
                Assert.IsFalse(await ScalarAsync<bool>(connection, "SELECT pg_is_in_recovery()", token));
                Assert.AreEqual("00000001", await ScalarAsync<string>(connection, Timeline, token));
                await ExecuteAsync(connection, "INSERT INTO kept VALUES (4)", token);
                Assert.AreEqual("reader", await LogInAsync(restored, "reader", "reader-secret", token));
                Assert.StartsWith("no pg_hba.conf entry for host \"127.0.0.1\", user \"outsider\"",
                    await RejectedLogins.AssertAsync(restored, () => LogInAsync(restored, "outsider", "outsider-secret", token),
                        PostgresErrorCodes.InvalidAuthorizationSpecification, token));
                Assert.AreEqual($"127.0.0.1:{restored.Port}:*:postgres:{restored.Password}\n",
                    await File.ReadAllTextAsync(restored.PasswordFilePath!, token));
                Assert.Contains("database system is ready to accept connections", restored.ReadServerLog());
            }

            Assert.IsFalse(Directory.Exists(restored.DataDirectory));
            Assert.IsTrue(File.Exists(Path.Join(backup.DataDirectory, "backup_label")));
            await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
            {
                Assert.AreEqual("1,2,3", await ScalarAsync<string>(connection, Rows, token));
            }

            // Without a WAL archive, archive recovery replays only what the backup holds, then leaves recovery.
            PostgresTestCluster archived = await backup.StartClusterAsync(new PostgresTestRestoreOptions { Recovery = PostgresRecoveryMode.Archive }, token);
            await using (archived)
            {
                Assert.IsNull(archived.WalArchiveDirectory);
                await using NpgsqlConnection connection = await archived.OpenConnectionAsync(token);
                Assert.AreEqual("1,2", await ScalarAsync<string>(connection, Rows, token));
                Assert.IsFalse(await ScalarAsync<bool>(connection, "SELECT pg_is_in_recovery()", token));
                Assert.AreEqual("00000002", await ScalarAsync<string>(connection, Timeline, token));
                Assert.IsFalse(File.Exists(Path.Join(archived.DataDirectory, "recovery.signal")));
                string log = archived.ReadServerLog();
                Assert.Contains("starting archive recovery", log);
                Assert.Contains("selected new timeline ID: 2", log);
            }

            Assert.IsFalse(Directory.Exists(archived.DataDirectory));
        }

        Assert.IsFalse(Directory.Exists(backup.DataDirectory));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => backup.StartClusterAsync(cancellationToken: token));
    }

    /// <summary>
    /// A cluster started from an older backup on a stopped source's port takes the source's place: it serves the port
    /// with the backup's rows, the source cannot start while it runs, and the source starts with its own rows after the
    /// restored cluster is disposed.
    /// </summary>
    [TestMethod]
    public async Task BackupsTakeTheSourcePlace()
    {
        CancellationToken token = context.CancellationToken;
        await using PostgresTestCluster source = await PostgresTestCluster.StartAsync(
            await IntegrationEnvironment.CreateOptionsAsync(token), token);
        await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1);", token);
        }

        await using PostgresTestBackup backup = await source.CreateBaseBackupAsync(token);
        await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, "INSERT INTO kept VALUES (2)", token);
        }

        await source.StopAsync(cancellationToken: token);
        PostgresTestCluster restored = await backup.StartClusterAsync(new PostgresTestRestoreOptions { Port = source.Port }, token);
        await using (restored)
        {
            Assert.AreEqual(source.Port, restored.Port);
            await using NpgsqlConnection connection = await restored.OpenConnectionAsync(token);
            Assert.AreEqual("1", await ScalarAsync<string>(connection, Rows, token));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => source.StartAsync(token));
        }

        await source.StartAsync(token);
        await using NpgsqlConnection original = await source.OpenConnectionAsync(token);
        Assert.AreEqual("1,2", await ScalarAsync<string>(original, Rows, token));
    }

    /// <summary>
    /// A copy of a stopped data directory starts later in the original's place, continuing the original's timeline
    /// from the point the copy was made. A copy made after an immediate shutdown recovers committed rows. A running
    /// cluster cannot be copied.
    /// </summary>
    [TestMethod]
    public async Task CopiesOfStoppedClustersStartInTheirPlace()
    {
        CancellationToken token = context.CancellationToken;
        await using PostgresTestCluster source = await PostgresTestCluster.StartAsync(
            Configure(await IntegrationEnvironment.CreateOptionsAsync(token), [Rules]), token);
        await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, "CREATE ROLE reader LOGIN PASSWORD 'reader-secret'; CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1);", token);
        }

        InvalidOperationException running = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => source.CopyDataDirectoryAsync(token));
        Assert.AreEqual("Stop the cluster before copying its data directory.", running.Message);
        await source.StopAsync(cancellationToken: token);
        await using PostgresTestBackup copy = await source.CopyDataDirectoryAsync(token);
        Assert.IsFalse(copy.IsBaseBackup);
        Assert.IsTrue(File.Exists(Path.Join(copy.DataDirectory, "PG_VERSION")));
        await source.StartAsync(token);
        await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, "INSERT INTO kept VALUES (2)", token);
            await ExecuteAsync(connection, "BEGIN; INSERT INTO kept VALUES (3);", token);
            await source.StopAsync(PostgresShutdownMode.Immediate, token);
        }

        await using PostgresTestBackup crashed = await source.CopyDataDirectoryAsync(token);
        PostgresTestCluster restored = await copy.StartClusterAsync(new PostgresTestRestoreOptions { Port = source.Port }, token);
        await using (restored)
        {
            await using NpgsqlConnection connection = await restored.OpenConnectionAsync(token);
            Assert.AreEqual("1", await ScalarAsync<string>(connection, Rows, token));
            Assert.AreEqual(source.Port.ToString(CultureInfo.InvariantCulture), await ScalarAsync<string>(connection, "SHOW port", token));
            Assert.AreEqual("00000001", await ScalarAsync<string>(connection, Timeline, token));
            Assert.AreEqual("reader", await LogInAsync(restored, "reader", "reader-secret", token));
            Assert.DoesNotContain("automatic recovery in progress", restored.ReadServerLog());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => source.StartAsync(token));
        }

        Assert.IsFalse(Directory.Exists(restored.DataDirectory));
        PostgresTestCluster recovered = await crashed.StartClusterAsync(cancellationToken: token);
        await using (recovered)
        {
            await using NpgsqlConnection connection = await recovered.OpenConnectionAsync(token);
            Assert.AreEqual("1,2", await ScalarAsync<string>(connection, Rows, token));
            Assert.Contains("database system was not properly shut down; automatic recovery in progress", recovered.ReadServerLog());
        }

        await source.StartAsync(token);
        await using NpgsqlConnection original = await source.OpenConnectionAsync(token);
        Assert.AreEqual("1,2", await ScalarAsync<string>(original, Rows, token));
    }

    /// <summary>
    /// Archive recovery from a base backup and the source's WAL archive stops at the backup's end, a WAL location, a
    /// transaction and a time, and promotes there onto a new timeline.
    /// </summary>
    [TestMethod]
    public async Task ArchiveRecoveryPromotesAtEachTarget()
    {
        CancellationToken token = context.CancellationToken;
        ArchivedHistory history = await ArchiveHistoryAsync(token);
        await using (history.Source)
        await using (history.Backup)
        {
            (PostgresRecoveryTarget Target, bool Inclusive, string Rows)[] cases =
            [
                (PostgresRecoveryTarget.Immediate, true, string.Empty),
                (PostgresRecoveryTarget.Lsn(history.AfterTwo), true, "1,2"),
                (PostgresRecoveryTarget.TransactionId(history.Two), false, "1"),
                (PostgresRecoveryTarget.TransactionId(history.Two), true, "1,2"),
                (PostgresRecoveryTarget.Time(history.AfterThree), true, "1,2,3"),
            ];
            foreach ((PostgresRecoveryTarget target, bool inclusive, string rows) in cases)
            {
                await using PostgresTestCluster restored = await history.Backup.StartClusterAsync(new PostgresTestRestoreOptions
                {
                    Recovery = PostgresRecoveryMode.Archive,
                    RecoveryTarget = target,
                    RecoveryTargetAction = PostgresRecoveryTargetAction.Promote,
                    RecoveryTargetInclusive = inclusive,
                }, token);
                await using NpgsqlConnection connection = await restored.OpenConnectionAsync(token);
                Assert.AreEqual(rows, await ScalarAsync<string>(connection, Rows, token), target.Setting);
                Assert.IsFalse(await ScalarAsync<bool>(connection, "SELECT pg_is_in_recovery()", token));
                Assert.AreEqual("00000002", await ScalarAsync<string>(connection, Timeline, token));
                Assert.Contains("recovery stopping", restored.ReadServerLog());
                await ExecuteAsync(connection, "INSERT INTO kept VALUES (10)", token);
            }
        }
    }

    /// <summary>
    /// Archive recovery pauses at a restore point, read-only, until promotion; shuts down at one, leaving the cluster
    /// stopped on its held port; and without a target replays the whole archive. A restored cluster archives its new
    /// timeline into its own archive.
    /// </summary>
    [TestMethod]
    public async Task ArchiveRecoveryPausesShutsDownOrReplaysEverything()
    {
        CancellationToken token = context.CancellationToken;
        ArchivedHistory history = await ArchiveHistoryAsync(token);
        await using (history.Source)
        await using (history.Backup)
        {
            await using (PostgresTestCluster paused = await history.Backup.StartClusterAsync(new PostgresTestRestoreOptions
            {
                Recovery = PostgresRecoveryMode.Archive,
                RecoveryTarget = PostgresRecoveryTarget.RestorePoint("after_one"),
            }, token))
            {
                await using NpgsqlConnection connection = await paused.OpenConnectionAsync(token);
                Assert.IsTrue(await ScalarAsync<bool>(connection, "SELECT pg_is_in_recovery()", token));
                Assert.IsTrue(await ScalarAsync<bool>(connection, "SELECT pg_is_wal_replay_paused()", token));
                Assert.AreEqual("1", await ScalarAsync<string>(connection, Rows, token));
                PostgresException readOnly = await Assert.ThrowsExactlyAsync<PostgresException>(
                    () => ExecuteAsync(connection, "INSERT INTO kept VALUES (10)", token));
                Assert.AreEqual(PostgresErrorCodes.ReadOnlySqlTransaction, readOnly.SqlState);
                await paused.PromoteAsync(token);
                Assert.IsFalse(await ScalarAsync<bool>(connection, "SELECT pg_is_in_recovery()", token));
                Assert.AreEqual("00000002", await ScalarAsync<string>(connection, Timeline, token));
                await ExecuteAsync(connection, "INSERT INTO kept VALUES (10)", token);
                Assert.AreEqual("1,10", await ScalarAsync<string>(connection, Rows, token));
            }

            PostgresTestCluster stopped = await history.Backup.StartClusterAsync(new PostgresTestRestoreOptions
            {
                Recovery = PostgresRecoveryMode.Archive,
                RecoveryTarget = PostgresRecoveryTarget.RestorePoint("after_one"),
                RecoveryTargetAction = PostgresRecoveryTargetAction.Shutdown,
            }, token);
            await using (stopped)
            {
                Assert.Contains("shutdown at recovery target", stopped.ReadServerLog());
                await Assert.ThrowsAsync<NpgsqlException>(() => stopped.OpenConnectionAsync(token));
                // .NET sets SO_REUSEADDR on Unix only for sockets created as TCP, so this one binds without it, as the
                // automatic binds the hold keeps off the port do.
                using var plain = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Unspecified);
                SocketException taken = Assert.ThrowsExactly<SocketException>(() => plain.Bind(new IPEndPoint(IPAddress.Loopback, stopped.Port)));
                Assert.AreEqual(SocketError.AddressAlreadyInUse, taken.SocketErrorCode);
            }

            Assert.IsFalse(Directory.Exists(stopped.DataDirectory));
            PostgresTestCluster replayed = await history.Backup.StartClusterAsync(
                new PostgresTestRestoreOptions { Recovery = PostgresRecoveryMode.Archive }, token);
            await using (replayed)
            {
                await using NpgsqlConnection connection = await replayed.OpenConnectionAsync(token);
                Assert.AreEqual("1,2,3,4", await ScalarAsync<string>(connection, Rows, token));
                Assert.AreEqual("00000002", await ScalarAsync<string>(connection, Timeline, token));
                Assert.IsNotNull(replayed.WalArchiveDirectory);
                Assert.AreNotEqual(history.Source.WalArchiveDirectory, replayed.WalArchiveDirectory);
                await WaitForFileAsync(Path.Join(replayed.WalArchiveDirectory, "00000002.history"), token);
                Assert.IsFalse(File.Exists(Path.Join(history.Source.WalArchiveDirectory!, "00000002.history")));
            }

            Assert.IsFalse(Directory.Exists(replayed.WalArchiveDirectory));
        }

        Assert.IsFalse(Directory.Exists(history.Source.WalArchiveDirectory));
    }

    /// <summary>
    /// A cluster that another account runs takes base backups, copies and WAL archives that account owns, and clusters
    /// and standbys start from them as that account.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task AnotherAccountRestoresItsClusters()
    {
        CancellationToken token = context.CancellationToken;
        string account = IntegrationEnvironment.RequireRunAsAccount();
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        string dataBase = await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        try
        {
            await using PostgresTestCluster source = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
            {
                Installation = defaults.Installation,
                DataDirectoryBase = dataBase,
                LogDirectory = defaults.LogDirectory,
                StartupTimeout = defaults.StartupTimeout,
                RunAs = account,
                HostBasedAuthentication = [Rules],
                ArchiveWal = true,
            }, token);
            await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
            {
                await ExecuteAsync(connection, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1);", token);
            }

            await using PostgresTestBackup backup = await source.CreateBaseBackupAsync(token);
            Assert.IsFalse(File.Exists(Path.Join(backup.DataDirectory, "PG_VERSION")), "The backup is private to the account.");
            await using (NpgsqlConnection connection = await source.OpenConnectionAsync(token))
            {
                await ExecuteAsync(connection, "INSERT INTO kept VALUES (2)", token);
                await SwitchAndArchiveAsync(connection, token);
            }

            await using (PostgresTestCluster restored = await backup.StartClusterAsync(
                new PostgresTestRestoreOptions { Recovery = PostgresRecoveryMode.Archive }, token))
            {
                Assert.StartsWith(dataBase + "/", restored.DataDirectory);
                Assert.StartsWith(dataBase + "/", restored.WalArchiveDirectory);
                await using NpgsqlConnection connection = await restored.OpenConnectionAsync(token);
                Assert.AreEqual("1,2", await ScalarAsync<string>(connection, Rows, token));
                Assert.AreEqual("00000002", await ScalarAsync<string>(connection, Timeline, token));
            }

            await using (PostgresTestCluster standby = await source.StartStandbyAsync(new PostgresTestStandbyOptions { SlotName = "ankus_standby" }, token))
            {
                await using NpgsqlConnection connection = await standby.OpenConnectionAsync(token);
                Assert.AreEqual("1,2", await ScalarAsync<string>(connection, Rows, token));
                await standby.PromoteAsync(token);
                Assert.AreEqual("00000002", await ScalarAsync<string>(connection, Timeline, token));
            }

            await source.StopAsync(cancellationToken: token);
            await using PostgresTestBackup copy = await source.CopyDataDirectoryAsync(token);
            await using PostgresTestCluster copied = await copy.StartClusterAsync(new PostgresTestRestoreOptions { Port = source.Port }, token);
            await using NpgsqlConnection copiedConnection = await copied.OpenConnectionAsync(token);
            Assert.AreEqual("1,2", await ScalarAsync<string>(copiedConnection, Rows, token));
            Assert.AreEqual("postgres", await LogInAsync(copied, "postgres", copied.Password, token));
        }
        finally
        {
            await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
        }
    }

    /// <summary>
    /// Recovery settings are checked before anything is copied.
    /// </summary>
    [TestMethod]
    public async Task RestoreOptionsAreValidated()
    {
        CancellationToken token = context.CancellationToken;
        await using PostgresTestCluster source = await PostgresTestCluster.StartAsync(await IntegrationEnvironment.CreateOptionsAsync(token), token);
        await using PostgresTestBackup backup = await source.CreateBaseBackupAsync(token);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => backup.StartClusterAsync(new PostgresTestRestoreOptions { Port = 0 }, token));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => backup.StartClusterAsync(new PostgresTestRestoreOptions { Recovery = (PostgresRecoveryMode)3 }, token));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => backup.StartClusterAsync(new PostgresTestRestoreOptions
        {
            Recovery = PostgresRecoveryMode.Archive,
            RecoveryTarget = PostgresRecoveryTarget.Immediate,
            RecoveryTargetAction = (PostgresRecoveryTargetAction)3,
        }, token));
        ArgumentException crash = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => backup.StartClusterAsync(new PostgresTestRestoreOptions { RecoveryTarget = PostgresRecoveryTarget.Immediate }, token));
        Assert.StartsWith("A recovery target or timeline needs archive or standby recovery", crash.Message);
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => backup.StartClusterAsync(new PostgresTestRestoreOptions { RecoveryTargetTimeline = "latest" }, token));
        foreach (string timeline in new[] { "0", "2x", "-1", " 2", "newest" })
        {
            ArgumentException invalid = await Assert.ThrowsExactlyAsync<ArgumentException>(() => backup.StartClusterAsync(
                new PostgresTestRestoreOptions { Recovery = PostgresRecoveryMode.Archive, RecoveryTargetTimeline = timeline }, token));
            Assert.StartsWith("Select 'latest', 'current' or a timeline ID from 1", invalid.Message, timeline);
        }

        Assert.ThrowsExactly<ArgumentException>(() => PostgresRecoveryTarget.RestorePoint(string.Empty));
        Assert.ThrowsExactly<ArgumentException>(() => PostgresRecoveryTarget.RestorePoint("two\nlines"));
        Assert.AreEqual("recovery_target|immediate", Describe(PostgresRecoveryTarget.Immediate));
        Assert.AreEqual("recovery_target_name|it's", Describe(PostgresRecoveryTarget.RestorePoint("it's")));
        Assert.AreEqual("recovery_target_lsn|16/B374D848", Describe(PostgresRecoveryTarget.Lsn(new NpgsqlLogSequenceNumber(0x16B374D848))));
        Assert.AreEqual("recovery_target_xid|4294967298", Describe(PostgresRecoveryTarget.TransactionId(4294967298)));
        Assert.AreEqual("recovery_target_time|2026-12-31 17:00:00.123456+00", Describe(PostgresRecoveryTarget.Time(
            new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.FromHours(-5)).AddTicks(1234560))));
    }

    /// <summary>
    /// The archive's commands quote its directory for the shell that runs them and escape PostgreSQL's <c>%</c>.
    /// </summary>
    [TestMethod]
    public void ArchiveCommandsQuoteTheirDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var archive = new WalArchive(PostgresServerAccount.Current, @"C:\runner\archive");
            Assert.AreEqual(@"copy /Y ""%p"" ""C:\runner\archive\%f""", archive.ArchiveCommand);
            Assert.AreEqual(@"copy /Y ""C:\runner\archive\%f"" ""%p""", archive.RestoreCommand);
        }
        else
        {
            var archive = new WalArchive(PostgresServerAccount.Current, "/tmp/it's 100%");
            Assert.AreEqual("cp %p '/tmp/it'\"'\"'s 100%%'/%f", archive.ArchiveCommand);
            Assert.AreEqual("cp '/tmp/it'\"'\"'s 100%%'/%f %p", archive.RestoreCommand);
        }

        Assert.AreEqual(@"'cp %p ''/a\\b''/%f'", PostgresTestCluster.QuoteSetting(@"cp %p '/a\b'/%f"));
    }

    /// <summary>
    /// An archive whose creation is canceled deletes its directory when another account's <c>mkdir</c> has already made
    /// it. That happens when <c>mkdir</c> finishes just before the cancellation reaches <c>sudo</c>, a window too short
    /// to hold, so here the directory exists before a creation whose token is already canceled.
    /// </summary>
    /// <returns>A task completing when the checks pass.</returns>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task CanceledArchiveCreationsDeleteTheDirectory()
    {
        CancellationToken token = context.CancellationToken;
        string name = IntegrationEnvironment.RequireRunAsAccount();
        PostgresServerAccount account = PostgresServerAccount.Create(name);
        string parent = await IntegrationEnvironment.CreateAccountDirectoryAsync(name, token);
        try
        {
            string directory = Path.Join(parent, "cluster.archive");
            await account.CreateDirectoryAsync(directory, token);
            Assert.AreEqual(0, await TestAsAccountAsync(name, directory, token));
            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => WalArchive.CreateAsync(account, directory, canceled.Token));
            Assert.AreEqual(1, await TestAsAccountAsync(name, directory, token), "The canceled creation left its directory.");
        }
        finally
        {
            await IntegrationEnvironment.DeleteAccountDirectoryAsync(name, parent);
        }
    }

    /// <summary>
    /// Tells whether a path exists, as the account that owns it sees it.
    /// </summary>
    /// <returns>The exit code of <c>test -e</c>: 0 when the path exists and 1 when it does not.</returns>
    private static async Task<int> TestAsAccountAsync(string account, string path, CancellationToken token)
    {
        ProcessResult result = await ProcessRunner.RunAsync("sudo", ["-n", "-u", account, "--", "test", "-e", path],
            new Dictionary<string, string?>(), token, workingDirectory: "/");
        return result.ExitCode;
    }

    /// <summary>
    /// Starts an archiving cluster, takes a base backup, and writes a history of rows, a restore point, a location, a
    /// transaction and a time, whose WAL the archive then holds.
    /// </summary>
    private static async Task<ArchivedHistory> ArchiveHistoryAsync(CancellationToken token)
    {
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        PostgresTestCluster source = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = defaults.PostgreSqlConfiguration,
            ArchiveWal = true,
        }, token);
        try
        {
            Assert.IsTrue(Directory.Exists(source.WalArchiveDirectory));
            await using NpgsqlConnection connection = await source.OpenConnectionAsync(token);
            await ExecuteAsync(connection, "CREATE TABLE kept (id integer)", token);
            PostgresTestBackup backup = await source.CreateBaseBackupAsync(token);
            await ExecuteAsync(connection, "INSERT INTO kept VALUES (1)", token);
            await ExecuteAsync(connection, "SELECT pg_create_restore_point('after_one')", token);
            await ExecuteAsync(connection, "BEGIN; INSERT INTO kept VALUES (2);", token);
            ulong two = ulong.Parse(await ScalarAsync<string>(connection, "SELECT pg_current_xact_id()::text", token), CultureInfo.InvariantCulture);
            await ExecuteAsync(connection, "COMMIT", token);
            NpgsqlLogSequenceNumber afterTwo = await ScalarAsync<NpgsqlLogSequenceNumber>(connection, "SELECT pg_current_wal_insert_lsn()", token);
            await ExecuteAsync(connection, "INSERT INTO kept VALUES (3)", token);
            DateTime afterThree = await ScalarAsync<DateTime>(connection, "SELECT clock_timestamp()", token);
            await ExecuteAsync(connection, "SELECT pg_sleep(0.1)", token);
            await ExecuteAsync(connection, "INSERT INTO kept VALUES (4)", token);
            await SwitchAndArchiveAsync(connection, token);
            return new ArchivedHistory(source, backup, two, afterTwo, new DateTimeOffset(afterThree, TimeSpan.Zero));
        }
        catch
        {
            await source.DisposeAsync();
            throw;
        }
    }

    private static async Task WaitForFileAsync(string path, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        while (!File.Exists(path))
        {
            await Task.Delay(100, limit.Token);
        }
    }

    private static string Describe(PostgresRecoveryTarget target) => target.Setting + "|" + target.Value;

    private static PostgresTestClusterOptions Configure(PostgresTestClusterOptions defaults, IReadOnlyList<string>? rules) => new()
    {
        Installation = defaults.Installation,
        DataDirectoryBase = defaults.DataDirectoryBase,
        LogDirectory = defaults.LogDirectory,
        StartupTimeout = defaults.StartupTimeout,
        // Verbose errors carry their SQLSTATE into the log, where RejectedLogins finds a rejected login's error.
        PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, "log_error_verbosity = verbose"],
        HostBasedAuthentication = rules,
    };

    /// <summary>
    /// An archiving cluster, a base backup taken before its history, and the marks in that history.
    /// </summary>
    /// <param name="source">The archiving cluster.</param>
    /// <param name="backup">The backup taken before row 1.</param>
    /// <param name="two">The transaction that inserted row 2.</param>
    /// <param name="afterTwo">The WAL location just after row 2's commit.</param>
    /// <param name="afterThree">A time between the commits of rows 3 and 4.</param>
    private sealed class ArchivedHistory(PostgresTestCluster source, PostgresTestBackup backup, ulong two,
        NpgsqlLogSequenceNumber afterTwo, DateTimeOffset afterThree)
    {
        /// <summary>
        /// Gets the archiving cluster.
        /// </summary>
        public PostgresTestCluster Source { get; } = source;

        /// <summary>
        /// Gets the backup taken before row 1.
        /// </summary>
        public PostgresTestBackup Backup { get; } = backup;

        /// <summary>
        /// Gets the transaction that inserted row 2.
        /// </summary>
        public ulong Two { get; } = two;

        /// <summary>
        /// Gets the WAL location just after row 2's commit.
        /// </summary>
        public NpgsqlLogSequenceNumber AfterTwo { get; } = afterTwo;

        /// <summary>
        /// Gets a time between the commits of rows 3 and 4.
        /// </summary>
        public DateTimeOffset AfterThree { get; } = afterThree;
    }
}
