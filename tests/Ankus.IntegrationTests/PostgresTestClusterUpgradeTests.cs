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
