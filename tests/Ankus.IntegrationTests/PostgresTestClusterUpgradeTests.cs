using System.Globalization;
using Ankus.PgConfig;
using Ankus.Testing;
using Npgsql;
using static Ankus.IntegrationTests.RecoverySql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Upgrades stopped clusters and fixtures to other installations with <c>pg_upgrade</c>, and checks them first.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterUpgradeTests(TestContext context)
{
    private const string Rules = "host all reader 127.0.0.1/32 scram-sha-256";

    private static readonly TimeSpan s_heldStartupTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How a server that <c>pg_upgrade</c> starts is held when the upgrade ends.
    /// </summary>
    private enum HeldServer
    {
        /// <summary>
        /// The server is ready and holds <c>pg_upgrade</c>'s first connection.
        /// </summary>
        Running,

        /// <summary>
        /// The server is held in its configuration and let go once the upgrade has waited past the startup timeout.
        /// </summary>
        Released,

        /// <summary>
        /// The server is held in its configuration until it is ended.
        /// </summary>
        Never,
    }

    /// <summary>
    /// A stopped cluster upgrades from the older of two installed majors to the newer one. The check reports the
    /// clusters compatible, and the upgraded cluster serves the original's port with its rows, databases, users,
    /// passwords, <c>pg_hba.conf</c> and data checksum setting, on the newer major. The original keeps its data and
    /// starts again once the upgraded cluster is disposed.
    /// </summary>
    [TestMethod]
    public async Task ClustersUpgradeToAnotherMajor()
    {
        CancellationToken token = context.CancellationToken;
        (PostgresInstallation older, PostgresInstallation newer) = await FindUpgradePairAsync(token);
        await UpgradeAndCompareAsync(older, new PostgresTestUpgradeOptions { Installation = newer }, newer.Version.Major, token);
    }

    /// <summary>
    /// A cluster upgrades within its own major, which <c>pg_upgrade</c> supports, with the same results.
    /// </summary>
    [TestMethod]
    public async Task ClustersUpgradeWithinTheirMajor()
    {
        CancellationToken token = context.CancellationToken;
        PostgresInstallation current = await IntegrationEnvironment.GetInstallationAsync(token);
        int major = current.Version.Major;
        await UpgradeAndCompareAsync(current, new PostgresTestUpgradeOptions { PostgresMajor = major }, major, token);
    }

    /// <summary>
    /// A check against an installation that lacks a library the cluster's functions use fails with the tool's report
    /// and the file that lists the library, the upgrade fails with the same report, and neither leaves a data
    /// directory behind or changes the original.
    /// </summary>
    [TestMethod]
    public async Task UpgradesReportWhatPgUpgradeFinds()
    {
        CancellationToken token = context.CancellationToken;
        PostgresInstallation installation = await IntegrationEnvironment.GetInstallationAsync(token);
        string dataBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata", "upgrade-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
            {
                Installation = installation,
                DataDirectoryBase = dataBase,
                LogDirectory = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-logs"),
                StartupTimeout = IntegrationEnvironment.StartupTimeout,
                HostBasedAuthentication = [Rules],
            }, token);
            await using (NpgsqlConnection connection = await cluster.OpenConnectionAsync(token))
            {
                // CREATE FUNCTION loads a C function's library even with check_function_bodies off, so the function
                // names an installed library first and the catalog row then points it at one that is missing.
                await ExecuteAsync(connection,
                    "CREATE FUNCTION missing() RETURNS integer AS '$libdir/plpgsql', 'plpgsql_call_handler' LANGUAGE C", token);
                await ExecuteAsync(connection, "UPDATE pg_proc SET probin = 'ankus_missing_library' WHERE proname = 'missing'", token);
            }

            var options = new PostgresTestUpgradeOptions { Installation = installation };
            InvalidOperationException running = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cluster.CheckUpgradeAsync(options, token));
            Assert.AreEqual("Stop the cluster before upgrading it.", running.Message);
            await cluster.StopAsync(cancellationToken: token);
            string rules = await File.ReadAllTextAsync(Path.Join(cluster.DataDirectory, "pg_hba.conf"), token);
            PostgresTestUpgradeReport report = await cluster.CheckUpgradeAsync(options, token);
            Assert.IsFalse(report.Succeeded, report.Output);
            Assert.Contains("loadable_libraries.txt ---", report.Output);
            Assert.Contains("could not access file \"ankus_missing_library\"", report.Output);
            Assert.AreEqual(cluster.DataDirectory, Assert.ContainsSingle(Directory.GetFileSystemEntries(dataBase)));
            InvalidOperationException failed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cluster.UpgradeAsync(options, token));
            Assert.StartsWith("The upgrade failed: pg_upgrade failed.", failed.Message);
            Assert.Contains("could not access file \"ankus_missing_library\"", failed.Message);
            Assert.AreEqual(cluster.DataDirectory, Assert.ContainsSingle(Directory.GetFileSystemEntries(dataBase)));
            Assert.AreEqual(rules, await File.ReadAllTextAsync(Path.Join(cluster.DataDirectory, "pg_hba.conf"), token));
            await cluster.StartAsync(token);
            await using NpgsqlConnection original = await cluster.OpenConnectionAsync(token);
            Assert.AreEqual(1, await ScalarAsync<int>(original, "SELECT count(*)::integer FROM pg_proc WHERE proname = 'missing'", token));
        }
        finally
        {
            if (Directory.Exists(dataBase))
            {
                Directory.Delete(dataBase, recursive: true);
            }
        }
    }

    /// <summary>
    /// An upgrade keeps the original's TLS files and installed client certificates, so clients verify the upgraded
    /// server with the same authority and its backends log in with the same certificates.
    /// </summary>
    [TestMethod]
    public async Task UpgradesKeepTlsFiles()
    {
        CancellationToken token = context.CancellationToken;
        await using (NpgsqlConnection probe = await PostgresFixture.Cluster.OpenConnectionAsync(token))
        {
            if (string.IsNullOrEmpty(await ScalarAsync<string>(probe, "SHOW ssl_library", token)))
            {
                Assert.Inconclusive("This PostgreSQL server was built without TLS support.");
            }
        }

        using PostgresTestCertificateAuthority authority = PostgresTestCertificateAuthority.Create();
        PostgresInstallation installation = await IntegrationEnvironment.GetInstallationAsync(token);
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = installation,
            DataDirectoryBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata"),
            LogDirectory = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-logs"),
            StartupTimeout = IntegrationEnvironment.StartupTimeout,
            HostBasedAuthentication = ["hostssl all carol 127.0.0.1/32 cert"],
            CertificateAuthority = authority,
        }, token);
        PostgresTestClientCertificate carol = authority.CreateClientCertificate("carol");
        PostgresTestClientCertificate installed = await cluster.InstallClientCertificateAsync(carol, token);
        await using (NpgsqlConnection connection = await cluster.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, "CREATE ROLE carol LOGIN", token);
        }

        string certificate = await File.ReadAllTextAsync(Path.Join(cluster.DataDirectory, "server.crt"), token);
        await cluster.StopAsync(cancellationToken: token);
        await using PostgresTestCluster upgraded = await cluster.UpgradeAsync(new PostgresTestUpgradeOptions { Installation = installation }, token);
        Assert.AreEqual(certificate, await File.ReadAllTextAsync(Path.Join(upgraded.DataDirectory, "server.crt"), token));
        string copied = Path.Join(upgraded.DataDirectory, Path.GetRelativePath(cluster.DataDirectory, installed.KeyPath));
        Assert.IsTrue(File.Exists(copied));
        PostgresTestClientCertificate second = await upgraded.InstallClientCertificateAsync(carol, token);
        Assert.AreEqual("2.crt", Path.GetFileName(second.CertificatePath));
        NpgsqlConnectionStringBuilder builder = upgraded.CreateConnectionStringBuilder();
        builder.Username = "carol";
        builder.Password = null;
        builder.SslMode = SslMode.VerifyFull;
        builder.RootCertificate = upgraded.RootCertificatePath;
        builder.SslCertificate = carol.CertificatePath;
        builder.SslKey = carol.KeyPath;
        await using var client = new NpgsqlConnection(builder.ConnectionString);
        await client.OpenAsync(token);
        Assert.AreEqual("carol|true", await ScalarAsync<string>(client,
            "SELECT current_user || '|' || ssl::text FROM pg_stat_ssl WHERE pid = pg_backend_pid()", token));
    }

    /// <summary>
    /// A fixture upgrades from the older of two installed majors to the newer one with its extension published for
    /// the newer major, which then runs the extension's functions and keeps rows they wrote.
    /// </summary>
    [TestMethod]
    public async Task FixturesUpgradeWithTheirExtension()
    {
        CancellationToken token = context.CancellationToken;
        (PostgresInstallation older, PostgresInstallation newer) = await FindUpgradePairAsync(token);
        // The copy sits at the sample's depth, where its relative SDK import still resolves.
        string project = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "upgrade-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(project);
        foreach (string file in Directory.GetFiles(Path.Join(IntegrationEnvironment.RepositoryRoot, "samples", "Ankus.Examples.Hello")))
        {
            File.Copy(file, Path.Join(project, Path.GetFileName(file)));
        }

        try
        {
            await using PostgresExtensionTest fixture = await PostgresExtensionTest.StartAsync(new PostgresExtensionTestOptions
            {
                ProjectPath = Path.Join(project, "Ankus.Examples.Hello.csproj"),
                Installation = older,
                DataDirectoryBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata"),
            }, token);
            await using (NpgsqlConnection connection = await fixture.Cluster.OpenConnectionAsync(token))
            {
                await ExecuteAsync(connection, "CREATE TABLE kept AS SELECT public.greet('kept') AS greeting", token);
            }

            await fixture.Cluster.StopAsync(cancellationToken: token);
            var options = new PostgresTestUpgradeOptions { PgConfigPath = newer.PgConfigPath };
            PostgresTestUpgradeReport report = await fixture.CheckUpgradeAsync(options, token);
            Assert.IsTrue(report.Succeeded, report.Output);
            Assert.Contains("Clusters are compatible", report.Output);
            await using PostgresExtensionTest upgraded = await fixture.UpgradeAsync(options, token);
            Assert.AreEqual(newer.Version.Major, upgraded.Cluster.Installation.Version.Major);
            Assert.AreEqual(fixture.Cluster.Port, upgraded.Cluster.Port);
            await using NpgsqlConnection upgradedConnection = await upgraded.Cluster.OpenConnectionAsync(token);
            Assert.AreEqual(newer.Version.Major, await ScalarAsync<int>(upgradedConnection,
                "SELECT current_setting('server_version_num')::integer / 10000", token));
            Assert.AreEqual("Hello, upgrade!", await ScalarAsync<string>(upgradedConnection, "SELECT public.greet('upgrade')", token));
            Assert.AreEqual("Hello, kept!", await ScalarAsync<string>(upgradedConnection, "SELECT greeting FROM kept", token));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    /// <summary>
    /// A cluster that another account runs upgrades as that account, into a data directory it owns.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task AnotherAccountUpgradesItsCluster()
    {
        CancellationToken token = context.CancellationToken;
        string account = IntegrationEnvironment.RequireRunAsAccount();
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        string dataBase = await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        try
        {
            await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
            {
                Installation = defaults.Installation,
                DataDirectoryBase = dataBase,
                LogDirectory = defaults.LogDirectory,
                StartupTimeout = defaults.StartupTimeout,
                RunAs = account,
                HostBasedAuthentication = [Rules],
            }, token);
            await using (NpgsqlConnection connection = await cluster.OpenConnectionAsync(token))
            {
                await ExecuteAsync(connection, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1);", token);
            }

            await cluster.StopAsync(cancellationToken: token);
            var options = new PostgresTestUpgradeOptions { Installation = defaults.Installation };
            PostgresTestUpgradeReport report = await cluster.CheckUpgradeAsync(options, token);
            Assert.IsTrue(report.Succeeded, report.Output);
            await using PostgresTestCluster upgraded = await cluster.UpgradeAsync(options, token);
            Assert.StartsWith(dataBase + "/", upgraded.DataDirectory);
            await using NpgsqlConnection upgradedConnection = await upgraded.OpenConnectionAsync(token);
            Assert.AreEqual("1", await ScalarAsync<string>(upgradedConnection, Rows, token));
        }
        finally
        {
            await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
        }
    }

    /// <summary>
    /// An upgrade or check that is canceled, or that runs out of <c>Timeout</c>, while <c>pg_upgrade</c> has the
    /// original's server or the new one starting or running, returns only after that server has shut down. No process
    /// or shared memory segment of it remains, nothing is left beside the original, and the original starts again on
    /// its own port with its rows. A starting server is held in its configuration before it writes
    /// <c>postmaster.pid</c> for longer than the cluster's <c>StartupTimeout</c>, and a running one holds
    /// <c>pg_upgrade</c>'s first connection in <c>post_auth_delay</c>.
    /// </summary>
    /// <param name="check">Whether to run <c>CheckUpgradeAsync</c> in place of <c>UpgradeAsync</c>.</param>
    /// <param name="newServer">Whether to end the upgrade at the new cluster's server in place of the original's.</param>
    /// <param name="starting">Whether to end it before that server writes <c>postmaster.pid</c>.</param>
    /// <param name="timeout">Whether to end it with its timeout in place of the caller's token.</param>
    /// <returns>A task completing when the checks pass.</returns>
    [TestMethod]
    [DataRow(false, false, true, false, DisplayName = "UpgradeAsync canceled while the original's server starts")]
    [DataRow(false, false, false, true, DisplayName = "UpgradeAsync out of time while the original's server runs")]
    [DataRow(false, true, true, true, DisplayName = "UpgradeAsync out of time while the new server starts")]
    [DataRow(false, true, false, false, DisplayName = "UpgradeAsync canceled while the new server runs")]
    [DataRow(true, false, true, true, DisplayName = "CheckUpgradeAsync out of time while the original's server starts")]
    [DataRow(true, false, false, false, DisplayName = "CheckUpgradeAsync canceled while the original's server runs")]
    [DataRow(true, true, true, false, DisplayName = "CheckUpgradeAsync canceled while the new server starts")]
    [DataRow(true, true, false, true, DisplayName = "CheckUpgradeAsync out of time while the new server runs")]
    public Task UpgradesEndedWithAServerUpStopIt(bool check, bool newServer, bool starting, bool timeout)
        => EndUpgradeWithServerUpAsync(check, newServer, starting ? HeldServer.Released : HeldServer.Running, timeout, otherAccount: false);

    /// <summary>
    /// An upgrade or check that is canceled, or that runs out of <c>Timeout</c>, while <c>pg_upgrade</c> starts a
    /// server that never finishes reading its configuration, ends that server once the wait for
    /// <c>postmaster.pid</c> that follows runs out. The server has not created its shared memory, so no process or
    /// segment of it remains, nothing is left beside the original, and the original starts again on its own port with
    /// its rows. Another account's upgrade runs under <c>sudo</c>, whose own processes run as root.
    /// </summary>
    /// <param name="check">Whether to run <c>CheckUpgradeAsync</c> in place of <c>UpgradeAsync</c>.</param>
    /// <param name="newServer">Whether to hold the new cluster's server in place of the original's.</param>
    /// <param name="timeout">Whether to end the upgrade with its timeout in place of the caller's token.</param>
    /// <param name="otherAccount">Whether another account runs the clusters.</param>
    /// <returns>A task completing when the checks pass.</returns>
    [TestMethod]
    [DataRow(false, false, true, false, DisplayName = "UpgradeAsync out of time while the original's server never starts")]
    [DataRow(false, true, false, false, DisplayName = "UpgradeAsync canceled while the new server never starts")]
    [DataRow(true, false, false, false, DisplayName = "CheckUpgradeAsync canceled while the original's server never starts")]
    [DataRow(true, true, true, false, DisplayName = "CheckUpgradeAsync out of time while the new server never starts")]
    [DataRow(false, true, true, true, DisplayName = "UpgradeAsync as another account out of time while the new server never starts")]
    public Task UpgradesEndedWhileAServerNeverWritesThePidFileEndIt(bool check, bool newServer, bool timeout, bool otherAccount)
        => EndUpgradeWithServerUpAsync(check, newServer, HeldServer.Never, timeout, otherAccount);

    /// <summary>
    /// An upgrade or check that is canceled, or that runs out of <c>Timeout</c>, while the new cluster's <c>initdb</c>
    /// holds its single-user <c>postgres</c> after that process created its shared memory, waits for <c>initdb</c> and
    /// fails once the test releases it. The process exits on its own and removes its segment, nothing is left in the
    /// upgrade's directory, and the original starts again on its own port with its rows.
    /// </summary>
    /// <param name="check">Whether to run <c>CheckUpgradeAsync</c> in place of <c>UpgradeAsync</c>.</param>
    /// <param name="timeout">Whether to end the upgrade with its timeout in place of the caller's token.</param>
    /// <param name="otherAccount">Whether another account runs the clusters.</param>
    /// <returns>A task completing when the checks pass.</returns>
    [TestMethod]
    [DataRow(false, false, false, DisplayName = "UpgradeAsync canceled")]
    [DataRow(false, true, false, DisplayName = "UpgradeAsync out of time")]
    [DataRow(true, false, false, DisplayName = "CheckUpgradeAsync canceled")]
    [DataRow(true, true, false, DisplayName = "CheckUpgradeAsync out of time")]
    [DataRow(false, false, true, DisplayName = "UpgradeAsync as another account canceled")]
    [DataRow(true, true, true, DisplayName = "CheckUpgradeAsync as another account out of time")]
    public async Task UpgradesEndedWhileTheNewInitDbRunsLetItFinish(bool check, bool timeout, bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using HeldInitDb held = await HeldInitDb.CreateAsync(defaults.Installation!, account, token);
        string dataBase = account is null ? defaults.DataDirectoryBase : await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        try
        {
            await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
            {
                Installation = defaults.Installation,
                DataDirectoryBase = dataBase,
                LogDirectory = defaults.LogDirectory,
                StartupTimeout = defaults.StartupTimeout,
                TimeProvider = held.Clock,
                RunAs = account,
            }, token);
            int port = cluster.Port;
            await using (NpgsqlConnection connection = await cluster.OpenConnectionAsync(token))
            {
                await ExecuteAsync(connection, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1), (2);", token);
            }

            await cluster.StopAsync(cancellationToken: token);
            var options = new PostgresTestUpgradeOptions
            {
                Installation = defaults.Installation,
                DataDirectoryBase = held.DataDirectoryBase,
                SharedDirectory = held.SharedDirectory,
            };
            using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task upgrading = held.Track<Task>(check ? cluster.CheckUpgradeAsync(options, canceling.Token) : cluster.UpgradeAsync(options, canceling.Token));
            await held.Gate.WaitForServerAsync(upgrading, token);
            using (ServerFootprint footprint = await ServerFootprint.FindInitDbServerAsync(held.DataDirectoryBase, token))
            {
                await footprint.AssertHasSegmentAsync(token);
                if (timeout)
                {
                    Assert.AreEqual(1, held.Clock.Expire());
                }
                else
                {
                    await canceling.CancelAsync();
                }

                Task finished = await Task.WhenAny(upgrading, Task.Delay(TimeSpan.FromSeconds(2), token));
                Assert.AreNotSame(upgrading, finished, "The upgrade returned while initdb was still running.");
                held.Gate.Release();
                Task ended = await Task.WhenAny(upgrading, Task.Delay(TimeSpan.FromMinutes(2), token));
                Assert.AreSame(upgrading, ended, "The upgrade did not finish within two minutes of initdb being released.");
                if (!timeout)
                {
                    await Assert.ThrowsAsync<OperationCanceledException>(() => upgrading);
                    Assert.IsFalse(token.IsCancellationRequested);
                }
                else if (check)
                {
                    await Assert.ThrowsExactlyAsync<TimeoutException>(() => upgrading);
                }
                else
                {
                    InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => upgrading);
                    Assert.StartsWith("The upgrade exceeded Timeout", error.Message);
                }

                await footprint.AssertGoneAsync(token);
            }

            await held.AssertEmptyAsync(token);
            await cluster.StartAsync(token);
            Assert.AreEqual(port, cluster.Port);
            await using NpgsqlConnection reopened = await cluster.OpenConnectionAsync(token);
            Assert.AreEqual("1,2", await ScalarAsync<string>(reopened, Rows, token));
        }
        finally
        {
            if (account is not null)
            {
                await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
            }
        }
    }

    /// <summary>
    /// An upgrade names exactly one installation.
    /// </summary>
    [TestMethod]
    public async Task UpgradeOptionsAreValidated()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestCluster cluster = PostgresFixture.Cluster;
        ArgumentException none = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => cluster.UpgradeAsync(new PostgresTestUpgradeOptions(), token));
        Assert.StartsWith("Select the installation to upgrade to with Installation, PostgresMajor or PgConfigPath.", none.Message);
        ArgumentException twice = await Assert.ThrowsExactlyAsync<ArgumentException>(() => cluster.CheckUpgradeAsync(
            new PostgresTestUpgradeOptions { Installation = cluster.Installation, PostgresMajor = cluster.Installation.Version.Major }, token));
        Assert.StartsWith("Installation already selects the PostgreSQL; leave PostgresMajor and PgConfigPath unset.", twice.Message);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => cluster.UpgradeAsync(
            new PostgresTestUpgradeOptions { Installation = cluster.Installation, Timeout = TimeSpan.Zero }, token));
    }

    /// <summary>
    /// Ends an upgrade or check while <c>pg_upgrade</c> has a server starting or running, and checks that the server
    /// is gone and that the original starts again on its own port with its rows.
    /// </summary>
    private async Task EndUpgradeWithServerUpAsync(bool check, bool newServer, HeldServer held, bool timeout, bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
        PostgresInstallation installation = await IntegrationEnvironment.GetInstallationAsync(token);
        string dataBase = account is null
            ? Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata", "upgrade-" + Guid.NewGuid().ToString("N")[..8])
            : await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        string upgradeBase = Path.Join(dataBase, "upgraded");
        var clock = new ManualTimeProvider();
        try
        {
            await using ConfigurationGate? gate = held == HeldServer.Running ? null : await ConfigurationGate.CreateAsync(token);
            string hold = gate?.Setting ?? "post_auth_delay = 600";
            await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
            {
                Installation = installation,
                DataDirectoryBase = dataBase,
                LogDirectory = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-logs"),
                // A short StartupTimeout shows that pg_ctl within pg_upgrade outlasts it for a server held longer.
                StartupTimeout = gate is null ? IntegrationEnvironment.StartupTimeout : s_heldStartupTimeout,
                TimeProvider = clock,
                RunAs = account,
            }, token);
            int port = cluster.Port;
            await using (NpgsqlConnection connection = await cluster.OpenConnectionAsync(token))
            {
                await ExecuteAsync(connection, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1), (2);", token);
            }

            await cluster.StopAsync(cancellationToken: token);
            // Another account's data directory is private to it, so its row holds the new server through the upgrade's settings.
            string settings = Path.Join(cluster.DataDirectory, "postgresql.auto.conf");
            string? configuration = null;
            if (!newServer)
            {
                configuration = await File.ReadAllTextAsync(settings, token);
                await File.AppendAllTextAsync(settings, hold + "\n", token);
            }

            var options = new PostgresTestUpgradeOptions
            {
                Installation = installation,
                DataDirectoryBase = upgradeBase,
                PostgreSqlConfiguration = newServer ? [hold] : null,
            };
            using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task upgrading = check ? cluster.CheckUpgradeAsync(options, canceling.Token) : cluster.UpgradeAsync(options, canceling.Token);
            Func<string?> directory = newServer ? () => FindUpgradedDirectory(upgradeBase) : () => cluster.DataDirectory;
            ServerFootprint footprint;
            if (gate is not null)
            {
                await gate.WaitForServerAsync(upgrading, token);
                footprint = await ServerFootprint.FindStartingAsync(directory()!, token);
            }
            else
            {
                footprint = await WaitForReadyServerAsync(directory, upgrading, token);
            }

            using (footprint)
            {
                if (timeout)
                {
                    Assert.AreEqual(1, clock.Expire());
                }
                else
                {
                    await canceling.CancelAsync();
                }

                if (gate is not null)
                {
                    // pg_upgrade's pg_ctl once gave up on the server after StartupTimeout and left it running.
                    Task finished = await Task.WhenAny(upgrading, Task.Delay(s_heldStartupTimeout + TimeSpan.FromSeconds(2), token));
                    Assert.AreNotSame(upgrading, finished, "The upgrade returned while its server was still starting.");
                    if (held == HeldServer.Released)
                    {
                        gate.Release();
                    }
                    else
                    {
                        await ExpireUntilEndedAsync(clock, upgrading, token);
                    }
                }

                Task ended = await Task.WhenAny(upgrading, Task.Delay(TimeSpan.FromMinutes(2), token));
                Assert.AreSame(upgrading, ended, "The upgrade did not finish within two minutes of being ended.");
                if (!timeout)
                {
                    await Assert.ThrowsAsync<OperationCanceledException>(() => upgrading);
                }
                else if (check)
                {
                    await Assert.ThrowsExactlyAsync<TimeoutException>(() => upgrading);
                }
                else
                {
                    InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => upgrading);
                    Assert.StartsWith("The upgrade exceeded Timeout", error.Message);
                }

                await footprint.AssertGoneAsync(token);
            }

            if (account is null)
            {
                Assert.IsFalse(File.Exists(Path.Join(cluster.DataDirectory, "postmaster.pid")), "The original's server did not shut down.");
            }

            Assert.IsFalse(Directory.Exists(upgradeBase) && Directory.EnumerateFileSystemEntries(upgradeBase).Any(),
                "The upgrade left files beside the original.");
            if (configuration is not null)
            {
                await File.WriteAllTextAsync(settings, configuration, token);
            }

            await cluster.StartAsync(token);
            Assert.AreEqual(port, cluster.Port);
            await using NpgsqlConnection reopened = await cluster.OpenConnectionAsync(token);
            Assert.AreEqual(port, await ScalarAsync<int>(reopened, "SELECT current_setting('port')::integer", token));
            Assert.AreEqual("1,2", await ScalarAsync<string>(reopened, Rows, token));
        }
        finally
        {
            if (account is not null)
            {
                await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
            }
            else if (Directory.Exists(dataBase))
            {
                Directory.Delete(dataBase, recursive: true);
            }
        }
    }

    /// <summary>
    /// Expires the clock until an upgrade ends, which fires the wait for <c>postmaster.pid</c> that follows its end once
    /// that wait begins.
    /// </summary>
    /// <param name="clock">The cluster's clock.</param>
    /// <param name="upgrading">The upgrade.</param>
    /// <param name="token">Cancels waiting.</param>
    /// <returns>A task completing once the upgrade has ended.</returns>
    private static async Task ExpireUntilEndedAsync(ManualTimeProvider clock, Task upgrading, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        while (!upgrading.IsCompleted)
        {
            _ = clock.Expire();
            await Task.WhenAny(upgrading, Task.Delay(20, limit.Token));
            limit.Token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Finds the data directory an upgrade creates in its own base directory, beside which it keeps its working
    /// directory.
    /// </summary>
    /// <param name="upgradeBase">The upgrade's <c>DataDirectoryBase</c>.</param>
    /// <returns>The data directory, or null until it exists.</returns>
    private static string? FindUpgradedDirectory(string upgradeBase)
        => Directory.Exists(upgradeBase)
            ? Directory.EnumerateDirectories(upgradeBase).FirstOrDefault(static path => !path.EndsWith(".upgrade", StringComparison.Ordinal))
            : null;

    /// <summary>
    /// Waits until <c>postmaster.pid</c> records that the server in a data directory is ready, and reads its footprint.
    /// </summary>
    /// <param name="directory">Finds the data directory, or returns null until it exists.</param>
    /// <param name="upgrading">The upgrade, which must not finish first.</param>
    /// <param name="token">Cancels waiting.</param>
    /// <returns>The server's footprint, which the caller disposes.</returns>
    private static async Task<ServerFootprint> WaitForReadyServerAsync(Func<string?> directory, Task upgrading, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        while (true)
        {
            if (upgrading.IsCompleted)
            {
                await upgrading;
                Assert.Fail("The upgrade finished before its server was ready.");
            }

            if (directory() is string found && IsReady(Path.Join(found, "postmaster.pid")))
            {
                return ServerFootprint.Read(found);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(5), limit.Token);
        }

        static bool IsReady(string file)
        {
            try
            {
                // The eighth line holds the server's status, which it rewrites as it starts.
                string[] lines = File.ReadAllLines(file);
                return lines.Length >= 8 && lines[7].Trim() == "ready";
            }
            catch (IOException)
            {
                // The file is missing until the server writes it.
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // Windows refuses to open a file that is being deleted.
                return false;
            }
        }
    }

    /// <summary>
    /// Chooses the run's installation and the nearest other installed major that <c>pg_upgrade</c> can move a cluster
    /// between, the older first. PostgreSQL 14.25, 15.20, 16.16, 17.12, 18.7 and 19 record an attribute version in
    /// each column's options, and an earlier minor release of a newer major rejects that option when
    /// <c>pg_upgrade</c> restores the schema, so such a pair is passed over.
    /// </summary>
    /// <param name="token">Cancels discovery.</param>
    /// <returns>The installations to upgrade from and to.</returns>
    private static async Task<(PostgresInstallation Older, PostgresInstallation Newer)> FindUpgradePairAsync(CancellationToken token)
    {
        PostgresInstallation current = await IntegrationEnvironment.GetInstallationAsync(token);
        IReadOnlyList<PostgresInstallation> others = await IntegrationEnvironment.FindOtherMajorsAsync(current.Version.Major, token);
        (PostgresInstallation Older, PostgresInstallation Newer)[] pairs =
            [.. others.Select(other => current.Version.Major < other.Version.Major ? (current, other) : (other, current))];
        if (pairs.Length == 0)
        {
            Assert.Inconclusive($"Only PostgreSQL {current.Version.Major} is installed.");
        }

        int supported = Array.FindIndex(pairs, static pair => !VersionsAttributes(pair.Older) || VersionsAttributes(pair.Newer));
        if (supported < 0)
        {
            Assert.Inconclusive($"PostgreSQL {pairs[0].Newer.Version} predates the attribute versions that PostgreSQL " +
                $"{pairs[0].Older.Version} records, so pg_upgrade cannot move its clusters. Name a current minor release " +
                $"with PG{pairs[0].Newer.Version.Major}_PG_CONFIG.");
        }

        return pairs[supported];
    }

    /// <summary>
    /// Reads whether an installation records attribute versions, from the function its bootstrap catalog defines for
    /// <c>pg_upgrade</c> to restore them.
    /// </summary>
    /// <param name="installation">The installation.</param>
    /// <returns>Whether the installation records attribute versions.</returns>
    private static bool VersionsAttributes(PostgresInstallation installation)
        => File.ReadAllText(Path.Join(installation.SharedDirectory, "postgres.bki"))
            .Contains("binary_upgrade_set_next_attribute_versions", StringComparison.Ordinal);

    /// <summary>
    /// Starts a cluster with rows, a second database, users, passwords and rules, stops it, checks and runs its
    /// upgrade, and compares the result.
    /// </summary>
    /// <param name="from">The installation to upgrade from.</param>
    /// <param name="options">The upgrade's target.</param>
    /// <param name="to">The target's major.</param>
    /// <param name="token">Cancels the test.</param>
    private static async Task UpgradeAndCompareAsync(PostgresInstallation from, PostgresTestUpgradeOptions options, int to,
        CancellationToken token)
    {
        await using PostgresTestCluster original = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = from,
            DataDirectoryBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata"),
            LogDirectory = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-logs"),
            StartupTimeout = IntegrationEnvironment.StartupTimeout,
            HostBasedAuthentication = [Rules],
            PostgreSqlConfiguration = ["log_connections = on", "log_error_verbosity = verbose"],
        }, token);
        string checksums;
        await using (NpgsqlConnection connection = await original.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, """
                CREATE ROLE reader LOGIN PASSWORD 'reader-secret';
                CREATE ROLE outsider LOGIN PASSWORD 'outsider-secret';
                CREATE TABLE kept (id integer, label text);
                INSERT INTO kept VALUES (1, 'one'), (2, 'two');
                GRANT SELECT ON kept TO reader;
                """, token);
            await ExecuteAsync(connection, "CREATE DATABASE second", token);
            checksums = await ScalarAsync<string>(connection, "SHOW data_checksums", token);
        }

        await original.StopAsync(cancellationToken: token);
        string rulesPath = Path.Join(original.DataDirectory, "pg_hba.conf");
        string rules = await File.ReadAllTextAsync(rulesPath, token);
        PostgresTestUpgradeReport report = await original.CheckUpgradeAsync(options, token);
        Assert.IsTrue(report.Succeeded, report.Output);
        Assert.Contains("Clusters are compatible", report.Output);
        Assert.AreEqual(rules, await File.ReadAllTextAsync(rulesPath, token));
        PostgresTestCluster upgraded = await original.UpgradeAsync(options, token);
        await using (upgraded)
        {
            Assert.AreEqual(original.Port, upgraded.Port);
            Assert.AreNotEqual(original.DataDirectory, upgraded.DataDirectory);
            Assert.StartsWith($"{to}-", Path.GetFileName(upgraded.DataDirectory));
            Assert.AreEqual(to, upgraded.Installation.Version.Major);
            Assert.AreEqual(original.Password, upgraded.Password);
            await using NpgsqlConnection connection = await upgraded.OpenConnectionAsync(token);
            Assert.AreEqual(to, await ScalarAsync<int>(connection, "SELECT current_setting('server_version_num')::integer / 10000", token));
            Assert.AreEqual(original.Port.ToString(CultureInfo.InvariantCulture), await ScalarAsync<string>(connection, "SHOW port", token));
            Assert.AreEqual("1,2", await ScalarAsync<string>(connection, Rows, token));
            Assert.AreEqual("one,two", await ScalarAsync<string>(connection, "SELECT string_agg(label, ',' ORDER BY id) FROM kept", token));
            Assert.AreEqual(checksums, await ScalarAsync<string>(connection, "SHOW data_checksums", token));
            Assert.IsTrue(await ScalarAsync<bool>(connection, "SELECT EXISTS (SELECT FROM pg_database WHERE datname = 'second')", token));
            Assert.AreEqual("reader", await LogInAsync(upgraded, "reader", "reader-secret", token));
            Assert.StartsWith("no pg_hba.conf entry for host \"127.0.0.1\", user \"outsider\"",
                await RejectedLogins.AssertAsync(upgraded, () => LogInAsync(upgraded, "outsider", "outsider-secret", token),
                    PostgresErrorCodes.InvalidAuthorizationSpecification, token));
            Assert.AreEqual(rules, await File.ReadAllTextAsync(Path.Join(upgraded.DataDirectory, "pg_hba.conf"), token));
            Assert.AreEqual(rules, await File.ReadAllTextAsync(rulesPath, token));
            Assert.Contains("connection authorized: user=reader", upgraded.ReadServerLog());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => original.StartAsync(token));
        }

        Assert.IsFalse(Directory.Exists(upgraded.DataDirectory));
        await original.StartAsync(token);
        await using NpgsqlConnection again = await original.OpenConnectionAsync(token);
        Assert.AreEqual(from.Version.Major, await ScalarAsync<int>(again, "SELECT current_setting('server_version_num')::integer / 10000", token));
        Assert.AreEqual("1,2", await ScalarAsync<string>(again, Rows, token));
    }
}
