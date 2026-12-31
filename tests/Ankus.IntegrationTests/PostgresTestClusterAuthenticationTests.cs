using System.Globalization;
using System.Security.AccessControl;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Proves a test cluster's <c>pg_hba.conf</c> rules, TLS and certificate logins against real servers, from test clients
/// and from the servers' own backends, which is how one cluster in a test connects to another.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterAuthenticationTests(TestContext context)
{
    private const string SingleLine = "must be one line of pg_hba.conf, without a line break or a trailing backslash.";

    /// <summary>
    /// The harness's line comes first and keeps its connections and the server's own backends working, the configured
    /// lines apply to every other connection, and one that no line allows is rejected. A spoke cluster's backend gets no
    /// password from the harness when it connects to the hub, as the superuser or as a role with a password there.
    /// </summary>
    [TestMethod]
    public async Task HostRulesFollowTheHarnessLine()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster hub = await PostgresTestCluster.StartAsync(
            Configure(defaults, ["host all alice 127.0.0.1/32 scram-sha-256", "host all spoke1 127.0.0.1/32 password"]), token);
        await using PostgresTestCluster spoke = await PostgresTestCluster.StartAsync(Configure(defaults, []), token);
        Assert.MatchesRegex("^[0-9A-F]{48}$", hub.Password);
        Assert.AreNotEqual(hub.Password, spoke.Password);
        await using NpgsqlConnection connection = await hub.OpenConnectionAsync(token);
        await ExecuteAsync(connection, """
            CREATE ROLE alice LOGIN PASSWORD 'alice-secret';
            CREATE ROLE bob LOGIN PASSWORD 'bob-secret';
            CREATE ROLE spoke1 LOGIN PASSWORD 'spoke1-secret';
            CREATE SCHEMA datatype;
            CREATE EXTENSION ankus_test WITH SCHEMA datatype;
            """, token);
        Assert.AreEqual(
            "host all,replication postgres 127.0.0.1 scram-sha-256;host all alice 127.0.0.1 scram-sha-256;host all spoke1 127.0.0.1 password",
            await ScalarAsync<string>(connection, """
                SELECT string_agg(type || ' ' || array_to_string(database, ',') || ' ' || array_to_string(user_name, ',') || ' ' ||
                    address || ' ' || auth_method, ';' ORDER BY line_number)
                FROM pg_hba_file_rules WHERE error IS NULL
                """, token));
        Assert.AreEqual(0L, await ScalarAsync<long>(connection, "SELECT count(*) FROM pg_hba_file_rules WHERE error IS NOT NULL", token));

        // Passwords are SCRAM secrets on every major, including PostgreSQL 13, whose default is MD5.
        Assert.AreEqual("scram-sha-256", await ScalarAsync<string>(connection, "SHOW password_encryption", token));
        Assert.AreEqual("SCRAM-SHA-256|SCRAM-SHA-256", await ScalarAsync<string>(connection,
            "SELECT string_agg(split_part(rolpassword, '$', 1), '|' ORDER BY rolname) FROM pg_authid WHERE rolname IN ('alice', 'postgres')",
            token));

        Assert.AreEqual("alice", await LogInAsync(hub, "alice", "alice-secret", token));
        PostgresException unlisted = await Assert.ThrowsExactlyAsync<PostgresException>(() => LogInAsync(hub, "bob", "bob-secret", token));
        Assert.AreEqual(PostgresErrorCodes.InvalidAuthorizationSpecification, unlisted.SqlState);
        Assert.StartsWith("no pg_hba.conf entry for host \"127.0.0.1\", user \"bob\", database \"ankus_tests\"", unlisted.MessageText);
        PostgresException wrongPassword = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => LogInAsync(hub, "postgres", "wrong", token));
        Assert.AreEqual(PostgresErrorCodes.InvalidPassword, wrongPassword.SqlState);
        Assert.AreEqual("password authentication failed for user \"postgres\"", wrongPassword.MessageText);

        // A backend opens a connection to its own server with only a database name.
        Assert.AreEqual("postgres", await ScalarAsync<string>(connection,
            "SELECT datatype.ordinary_query('dbname=ankus_tests', 'SELECT current_user', 1)", token));

        // The spoke's backends find a password only for the spoke itself, so a connection to the hub sends none unless its
        // conninfo has one, and the hub's password method never receives the spoke's superuser password.
        await using NpgsqlConnection spokeConnection = await spoke.OpenConnectionAsync(token);
        await ExecuteAsync(spokeConnection, """
            CREATE SCHEMA datatype;
            CREATE EXTENSION ankus_test WITH SCHEMA datatype;
            """, token);
        string target = Conninfo(("host", "127.0.0.1"), ("port", hub.Port.ToString(CultureInfo.InvariantCulture)), ("dbname", "ankus_tests"));
        await AssertNoPasswordSuppliedAsync(spokeConnection, target + " " + Conninfo(("user", "postgres")), token);
        await AssertNoPasswordSuppliedAsync(spokeConnection, target + " " + Conninfo(("user", "spoke1")), token);
        Assert.AreEqual("spoke1", await ScalarAsync<string>(spokeConnection, "SELECT datatype.ordinary_query(@connection, 'SELECT current_user', 1)",
            token, target + " " + Conninfo(("user", "spoke1"), ("password", "spoke1-secret"))));
        Assert.AreEqual("alice", await ScalarAsync<string>(spokeConnection, "SELECT datatype.ordinary_query(@connection, 'SELECT current_user', 1)",
            token, target + " " + Conninfo(("user", "alice"), ("password", "alice-secret"))));

        // An empty list leaves only the harness's line.
        Assert.AreEqual("postgres", await ScalarAsync<string>(spokeConnection,
            "SELECT datatype.ordinary_query('dbname=ankus_tests', 'SELECT current_user', 1)", token));
        PostgresException rejected = await Assert.ThrowsExactlyAsync<PostgresException>(() => LogInAsync(spoke, "alice", "alice-secret", token));
        Assert.StartsWith("no pg_hba.conf entry for host \"127.0.0.1\", user \"alice\"", rejected.MessageText);

        // The server's password and rules stay in force across a restart.
        await connection.CloseAsync();
        await hub.StopAsync(PostgresShutdownMode.Fast, token);
        await hub.StartAsync(token);
        await using NpgsqlConnection restarted = await hub.OpenConnectionAsync(token);
        Assert.AreEqual("postgres", await ScalarAsync<string>(restarted,
            "SELECT datatype.ordinary_query('dbname=ankus_tests', 'SELECT current_user', 1)", token));
        await Assert.ThrowsExactlyAsync<PostgresException>(() => LogInAsync(hub, "bob", "bob-secret", token));
    }

    /// <summary>
    /// The server's processes get the superuser's password from an owner-only password file in the data directory, whose
    /// one line escapes the colon in the superuser's name as libpq reads it, so a backend reaches its own server with only
    /// a database name. PostgreSQL rejects a backslash in the name of the superuser that owns plpgsql.
    /// </summary>
    [TestMethod]
    public async Task BackendsReadThePasswordFile()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        const string userName = "hub:admin";
        PostgresTestClusterOptions options = Configure(defaults, []);
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = options.Installation,
            DataDirectoryBase = options.DataDirectoryBase,
            LogDirectory = options.LogDirectory,
            StartupTimeout = options.StartupTimeout,
            PostgreSqlConfiguration = options.PostgreSqlConfiguration,
            HostBasedAuthentication = options.HostBasedAuthentication,
            UserName = userName,
        }, token);
        string passwordFile = Path.Join(cluster.DataDirectory, PostgresTestCluster.PasswordFileName);
        Assert.AreEqual(passwordFile, cluster.PasswordFilePath);
        AssertOwnerOnly(passwordFile);
        Assert.AreEqual($"127.0.0.1:{cluster.Port}:*:hub\\:admin:{cluster.Password}\n", await File.ReadAllTextAsync(passwordFile, token));

        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        await ExecuteAsync(connection, "CREATE SCHEMA datatype; CREATE EXTENSION ankus_test WITH SCHEMA datatype;", token);
        Assert.AreEqual(userName, await ScalarAsync<string>(connection,
            "SELECT datatype.ordinary_query('dbname=ankus_tests', 'SELECT current_user', 1)", token));

        // The file's line names the server by its address, so a connection that names it otherwise finds no password.
        await AssertNoPasswordSuppliedAsync(connection, "host=localhost hostaddr=127.0.0.1 dbname=ankus_tests", token);
    }

    /// <summary>
    /// A backend's child process, as <c>pg_dump</c> would be, inherits the password file and no password. On Linux the
    /// postmaster's own environment shows the same; a backend's is overwritten by its process title.
    /// </summary>
    [TestMethod]
    public async Task ServerEnvironmentsHoldNoPassword()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(Configure(defaults, []), token);
        string password = cluster.Password ?? throw new InvalidOperationException("A cluster with rules has a password.");
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);

        // CSV with a delimiter and quote that never occur keeps each line whole, and LATIN1 accepts any byte.
        string program = OperatingSystem.IsWindows() ? "set" : "env";
        await ExecuteAsync(connection, $"""
            CREATE TEMPORARY TABLE child_environment (entry text);
            COPY child_environment FROM PROGRAM '{program}' WITH (FORMAT csv, DELIMITER E'\x01', QUOTE E'\x02', ENCODING 'LATIN1');
            """, token);
        string child = await ScalarAsync<string>(connection, "SELECT string_agg(entry, E'\\n') FROM child_environment", token);
        AssertHoldsNoPassword(child.Split('\n'), cluster, password);
        if (OperatingSystem.IsLinux())
        {
            int postmaster = int.Parse(File.ReadLines(Path.Join(cluster.DataDirectory, "postmaster.pid")).First(), CultureInfo.InvariantCulture);
            AssertHoldsNoPassword((await File.ReadAllTextAsync($"/proc/{postmaster}/environ", token)).Split('\0'), cluster, password);
        }
    }

    /// <summary>
    /// A cluster that keeps <c>initdb</c>'s rules has no password, and a rule that would continue onto another line of
    /// <c>pg_hba.conf</c> is rejected before the cluster or a fixture's publication starts. From PostgreSQL 14 a line that
    /// ends with a backslash continues onto the next, whether it is a rule split across entries or a comment.
    /// </summary>
    [TestMethod]
    public async Task HostRulesAreSingleLines()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        IReadOnlyList<string>[] invalid =
        [
            ["host all all 127.0.0.1/32 trust\nlocal all all trust"], ["host\rall"], [null!],
            ["host all all \\", "127.0.0.1/32 trust"], ["# spokes \\", "host all spoke1 127.0.0.1/32 trust"],
            ["host all all 127.0.0.1/32 trust \\"],
        ];
        foreach (IReadOnlyList<string> rules in invalid)
        {
            ArgumentException error = await Assert.ThrowsExactlyAsync<ArgumentException>(
                () => PostgresTestCluster.StartAsync(Configure(defaults, ["host all all 127.0.0.1/32 trust", .. rules]), token));
            Assert.StartsWith($"HostBasedAuthentication line 2 {SingleLine}", error.Message);
            ArgumentException fixture = Assert.ThrowsExactly<ArgumentException>(() => PostgresExtensionTest.StartAsync(
                new PostgresExtensionTestOptions { ProjectPath = "missing.csproj", HostBasedAuthentication = rules }, token));
            Assert.StartsWith($"HostBasedAuthentication line 1 {SingleLine}", fixture.Message);
        }

        await using PostgresTestCluster trusting = await PostgresTestCluster.StartAsync(defaults, token);
        Assert.IsNull(trusting.Password);
        Assert.IsNull(trusting.RootCertificatePath);
        Assert.AreEqual("postgres", trusting.UserName);
        Assert.IsNull(trusting.CreateConnectionStringBuilder().Password);
    }

    /// <summary>
    /// The server certificate is valid for the address the cluster listens on, so <c>verify-full</c> succeeds there,
    /// from Npgsql and from a backend's libpq, and fails for another host name that reaches the same server.
    /// </summary>
    [TestMethod]
    public async Task VerifyFullAcceptsTheClusterAddress()
    {
        CancellationToken token = context.CancellationToken;
        await RequireTlsAsync(token);
        using PostgresTestCertificateAuthority authority = PostgresTestCertificateAuthority.Create();
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(Configure(defaults, null, authority), token);
        Assert.IsNull(cluster.Password);
        string rootCertificate = Path.Join(cluster.DataDirectory, "root.crt");
        Assert.AreEqual(rootCertificate, cluster.RootCertificatePath);
        Assert.AreEqual(await File.ReadAllTextAsync(authority.CertificatePath, token), await File.ReadAllTextAsync(rootCertificate, token));
        AssertOwnerOnly(Path.Join(cluster.DataDirectory, "server.key"));

        using X509Certificate2 server = X509Certificate2.CreateFromPem(
            await File.ReadAllTextAsync(Path.Join(cluster.DataDirectory, "server.crt"), token));
        Assert.AreEqual("127.0.0.1", server.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
        X509SubjectAlternativeNameExtension names = server.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.AreSequenceEqual(["127.0.0.1"], [.. names.EnumerateIPAddresses().Select(static address => address.ToString())]);
        Assert.IsEmpty(names.EnumerateDnsNames());
        Assert.IsTrue(BuildChain(server, authority));

        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        Assert.IsFalse(await ScalarAsync<bool>(connection, "SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()", token));
        NpgsqlConnectionStringBuilder builder = cluster.CreateConnectionStringBuilder();
        builder.SslMode = SslMode.VerifyFull;
        builder.RootCertificate = authority.CertificatePath;
        await using (var verified = new NpgsqlConnection(builder.ConnectionString))
        {
            await verified.OpenAsync(token);
            Assert.IsTrue(await ScalarAsync<bool>(verified, "SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()", token));
        }

        // localhost reaches the same server, but its certificate does not name it.
        builder.Host = "localhost";
        await using (var misnamed = new NpgsqlConnection(builder.ConnectionString))
        {
            Exception error = await Assert.ThrowsAsync<Exception>(() => misnamed.OpenAsync(token));
            Assert.IsTrue(Causes<AuthenticationException>(error), error.ToString());
        }

        builder.SslMode = SslMode.VerifyCA;
        await using (var authorityOnly = new NpgsqlConnection(builder.ConnectionString))
        {
            await authorityOnly.OpenAsync(token);
        }

        await ExecuteAsync(connection, "CREATE SCHEMA datatype; CREATE EXTENSION ankus_test WITH SCHEMA datatype;", token);
        string port = cluster.Port.ToString(CultureInfo.InvariantCulture);
        Assert.AreEqual("t", await ScalarAsync<string>(connection,
            "SELECT datatype.ordinary_query(@connection, 'SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()', 1)", token,
            Conninfo(("host", "127.0.0.1"), ("port", port), ("dbname", "ankus_tests"), ("sslmode", "verify-full"),
                ("sslrootcert", rootCertificate))));
        PostgresException backendMismatch = await Assert.ThrowsExactlyAsync<PostgresException>(() => ScalarAsync<string>(connection,
            "SELECT datatype.ordinary_query(@connection, 'SELECT 1', 1)", token,
            Conninfo(("host", "localhost"), ("hostaddr", "127.0.0.1"), ("port", port), ("dbname", "ankus_tests"),
                ("sslmode", "verify-full"), ("sslrootcert", rootCertificate))));
        Assert.StartsWith("could not connect to the server:", backendMismatch.MessageText);
        Assert.Contains("does not match host name \"localhost\"", backendMismatch.MessageText);
    }

    /// <summary>
    /// A <c>cert</c> line logs a client in as the role its certificate names. A certificate for another role, a missing
    /// certificate and one from another authority fail, and a backend logs in with a copy the cluster installed.
    /// </summary>
    [TestMethod]
    public async Task CertificatesLogInAsTheirRoles()
    {
        CancellationToken token = context.CancellationToken;
        await RequireTlsAsync(token);
        using PostgresTestCertificateAuthority authority = PostgresTestCertificateAuthority.Create();
        using PostgresTestCertificateAuthority foreign = PostgresTestCertificateAuthority.Create();
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(
            Configure(defaults, ["hostssl all carol 127.0.0.1/32 cert", "hostssl all dave 127.0.0.1/32 cert"], authority), token);
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        await ExecuteAsync(connection, "CREATE ROLE carol LOGIN; CREATE ROLE dave LOGIN;", token);
        PostgresTestClientCertificate carol = authority.CreateClientCertificate("carol");
        Assert.AreEqual("carol", carol.UserName);
        Assert.AreEqual(authority.CertificatePath, carol.RootCertificatePath);

        Assert.AreEqual("carol|true|/CN=carol", await LogInWithCertificateAsync(cluster, "carol", carol, token));
        PostgresException otherRole = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => LogInWithCertificateAsync(cluster, "dave", carol, token));
        Assert.AreEqual(PostgresErrorCodes.InvalidAuthorizationSpecification, otherRole.SqlState);
        Assert.AreEqual("certificate authentication failed for user \"dave\"", otherRole.MessageText);
        PostgresException missing = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => LogInWithCertificateAsync(cluster, "carol", null, token));
        Assert.AreEqual("connection requires a valid client certificate", missing.MessageText);
        PostgresException plain = await Assert.ThrowsExactlyAsync<PostgresException>(() => LogInAsync(cluster, "carol", null, token));
        Assert.StartsWith("no pg_hba.conf entry for host \"127.0.0.1\", user \"carol\"", plain.MessageText);

        PostgresTestClientCertificate stranger = foreign.CreateClientCertificate("carol");
        Exception untrusted = await Assert.ThrowsAsync<Exception>(() => LogInWithCertificateAsync(cluster, "carol", stranger, token));
        Assert.IsNotInstanceOfType<PostgresException>(untrusted);
        Assert.Contains("could not accept SSL connection: certificate verify failed",
            await WaitForLogAsync(cluster, "certificate verify failed", token));

        PostgresTestClientCertificate installed = await cluster.InstallClientCertificateAsync(carol, token);
        Assert.AreEqual("carol", installed.UserName);
        foreach (string path in new[] { installed.CertificatePath, installed.KeyPath, installed.RootCertificatePath })
        {
            Assert.StartsWith(Path.Join(cluster.DataDirectory, "ankus-client-certificates") + Path.DirectorySeparatorChar, path);
        }

        AssertOwnerOnly(installed.KeyPath);
        Assert.AreEqual(await File.ReadAllTextAsync(carol.KeyPath, token), await File.ReadAllTextAsync(installed.KeyPath, token));
        await ExecuteAsync(connection, "CREATE SCHEMA datatype; CREATE EXTENSION ankus_test WITH SCHEMA datatype;", token);
        Assert.AreEqual("carol", await ScalarAsync<string>(connection, "SELECT datatype.ordinary_query(@connection, 'SELECT current_user', 1)",
            token, Conninfo(("host", "127.0.0.1"), ("port", cluster.Port.ToString(CultureInfo.InvariantCulture)), ("dbname", "ankus_tests"),
                ("user", "carol"), ("sslmode", "verify-full"), ("sslrootcert", installed.RootCertificatePath),
                ("sslcert", installed.CertificatePath), ("sslkey", installed.KeyPath))));
        await cluster.DisposeAsync();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => cluster.InstallClientCertificateAsync(carol, token));
    }

    /// <summary>
    /// A certificate authority writes client keys that only their owner can read and certificates that chain to it, and
    /// owns its directory until it is disposed.
    /// </summary>
    [TestMethod]
    public void AuthoritiesIssueOwnerOnlyKeys()
    {
        string directory = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-ca-" + Guid.NewGuid().ToString("N"));
        PostgresTestCertificateAuthority authority;
        using (authority = PostgresTestCertificateAuthority.Create(directory))
        {
            Assert.AreEqual(Path.GetFullPath(directory), authority.DirectoryPath);
            Assert.AreEqual(Path.Join(authority.DirectoryPath, "root.crt"), authority.CertificatePath);
            Assert.IsFalse(authority.Certificate.HasPrivateKey);
            X509BasicConstraintsExtension constraints = authority.Certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single();
            Assert.IsTrue(constraints.CertificateAuthority);
            PostgresTestClientCertificate first = authority.CreateClientCertificate("first role");
            PostgresTestClientCertificate second = authority.CreateClientCertificate("first role");
            Assert.AreNotEqual(first.KeyPath, second.KeyPath);
            AssertOwnerOnly(first.KeyPath);
            using X509Certificate2 client = X509Certificate2.CreateFromPemFile(first.CertificatePath, first.KeyPath);
            Assert.AreEqual("first role", client.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
            Assert.IsTrue(client.HasPrivateKey);
            Assert.IsTrue(BuildChain(client, authority));
            Assert.AreEqual("1.3.6.1.5.5.7.3.2",
                client.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages[0].Value);
            Assert.ThrowsExactly<IOException>(() => PostgresTestCertificateAuthority.Create(directory));
            Assert.ThrowsExactly<ArgumentException>(() => authority.CreateClientCertificate(""));
        }

        Assert.IsFalse(Directory.Exists(directory));
        Assert.ThrowsExactly<ObjectDisposedException>(() => authority.CreateClientCertificate("late"));
    }

    /// <summary>
    /// A cluster that another account runs serves TLS with a key that account owns, which PostgreSQL requires, and its
    /// backends log in with a client certificate the cluster installed for that account, which libpq requires.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task AnotherAccountOwnsTheClusterKeys()
    {
        CancellationToken token = context.CancellationToken;
        string account = IntegrationEnvironment.RequireRunAsAccount();
        await RequireTlsAsync(token);
        using PostgresTestCertificateAuthority authority = PostgresTestCertificateAuthority.Create();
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
                PostgreSqlConfiguration = ["log_connections = on"],
                HostBasedAuthentication = ["hostssl all carol 127.0.0.1/32 cert"],
                CertificateAuthority = authority,
            }, token);
            PostgresTestClientCertificate carol = authority.CreateClientCertificate("carol");
            PostgresTestClientCertificate installed = await cluster.InstallClientCertificateAsync(carol, token);
            Assert.AreEqual($"{account} 600", await StatAsAsync(account, Path.Join(cluster.DataDirectory, "server.key"), token));
            Assert.AreEqual($"{account} 600", await StatAsAsync(account, installed.KeyPath, token));
            Assert.AreEqual($"{account} 600", await StatAsAsync(account, Path.Join(cluster.DataDirectory, PostgresTestCluster.PasswordFileName), token));
            Assert.IsFalse(File.Exists(installed.KeyPath), "The data directory is private to the account.");

            await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
            await ExecuteAsync(connection, "CREATE ROLE carol LOGIN REPLICATION; CREATE PUBLICATION everything FOR ALL TABLES;", token);
            Assert.AreEqual("carol|true|/CN=carol", await LogInWithCertificateAsync(cluster, "carol", carol, token));

            // Creating a subscription connects from this backend, which runs as the account, to fetch the publication.
            string conninfo = Conninfo(("host", "127.0.0.1"), ("port", cluster.Port.ToString(CultureInfo.InvariantCulture)),
                ("dbname", "ankus_tests"), ("user", "carol"), ("sslmode", "verify-full"), ("sslrootcert", installed.RootCertificatePath),
                ("sslcert", installed.CertificatePath), ("sslkey", installed.KeyPath));
            await ExecuteAsync(connection, $"""
                CREATE SUBSCRIPTION pulled CONNECTION '{conninfo.Replace("'", "''", StringComparison.Ordinal)}' PUBLICATION everything
                    WITH (connect = true, create_slot = false, enabled = false, slot_name = NONE);
                DROP SUBSCRIPTION pulled;
                """, token);
            Assert.Contains("replication connection authorized: user=carol application_name=pulled SSL enabled",
                await WaitForLogAsync(cluster, "replication connection authorized: user=carol", token));

            // A subscription to its own server with only a database name logs in with the account's password file.
            await ExecuteAsync(connection, """
                CREATE SUBSCRIPTION own CONNECTION 'dbname=ankus_tests' PUBLICATION everything
                    WITH (connect = true, create_slot = false, enabled = false, slot_name = NONE);
                DROP SUBSCRIPTION own;
                """, token);
            Assert.Contains("replication connection authorized: user=postgres application_name=own",
                await WaitForLogAsync(cluster, "application_name=own", token));
        }
        finally
        {
            await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
        }
    }

    /// <summary>
    /// Copies the integration cluster settings with rules and TLS, logging each connection.
    /// </summary>
    private static PostgresTestClusterOptions Configure(PostgresTestClusterOptions defaults, IReadOnlyList<string>? rules,
        PostgresTestCertificateAuthority? authority = null) => new()
    {
        Installation = defaults.Installation,
        DataDirectoryBase = defaults.DataDirectoryBase,
        LogDirectory = defaults.LogDirectory,
        StartupTimeout = defaults.StartupTimeout,
        PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, "log_connections = on"],
        HostBasedAuthentication = rules,
        CertificateAuthority = authority,
    };

    /// <summary>
    /// Reports the test inconclusive when PostgreSQL was built without TLS, as source builds can be.
    /// </summary>
    private static async Task RequireTlsAsync(CancellationToken token)
    {
        await using NpgsqlConnection probe = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        if (string.IsNullOrEmpty(await ScalarAsync<string>(probe, "SHOW ssl_library", token)))
        {
            Assert.Inconclusive("This PostgreSQL server was built without TLS support.");
        }
    }

    private static async Task<string> LogInAsync(PostgresTestCluster cluster, string user, string? password, CancellationToken token)
    {
        NpgsqlConnectionStringBuilder builder = cluster.CreateConnectionStringBuilder();
        builder.Username = user;
        builder.Password = password;
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(token);
        return await ScalarAsync<string>(connection, "SELECT current_user", token);
    }

    private static async Task<string> LogInWithCertificateAsync(PostgresTestCluster cluster, string user,
        PostgresTestClientCertificate? certificate, CancellationToken token)
    {
        NpgsqlConnectionStringBuilder builder = cluster.CreateConnectionStringBuilder();
        builder.Username = user;
        builder.Password = null;
        builder.SslMode = SslMode.VerifyFull;
        builder.RootCertificate = certificate?.RootCertificatePath ?? cluster.RootCertificatePath;
        builder.SslCertificate = certificate?.CertificatePath;
        builder.SslKey = certificate?.KeyPath;
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(token);
        return await ScalarAsync<string>(connection,
            "SELECT current_user || '|' || ssl::text || '|' || client_dn FROM pg_stat_ssl WHERE pid = pg_backend_pid()", token);
    }

    /// <summary>
    /// Asserts that only the current account can read a file: mode 0600 on Unix, and on Windows a protected access list
    /// with one rule, for the current user.
    /// </summary>
    private static void AssertOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            FileSecurity security = new FileInfo(path).GetAccessControl();
            Assert.IsTrue(security.AreAccessRulesProtected);
            AuthorizationRuleCollection rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            FileSystemAccessRule rule = Assert.ContainsSingle(rules.OfType<FileSystemAccessRule>());
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            Assert.AreEqual(identity.User, rule.IdentityReference);
            Assert.AreEqual(AccessControlType.Allow, rule.AccessControlType);
            return;
        }

        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    /// <summary>
    /// Asserts that a backend's connection fails because libpq has no password to send.
    /// </summary>
    private static async Task AssertNoPasswordSuppliedAsync(NpgsqlConnection connection, string conninfo, CancellationToken token)
    {
        PostgresException missing = await Assert.ThrowsExactlyAsync<PostgresException>(() => ScalarAsync<string>(connection,
            "SELECT datatype.ordinary_query(@connection, 'SELECT 1', 1)", token, conninfo));
        Assert.StartsWith("could not connect to the server:", missing.MessageText);
        Assert.Contains("fe_sendauth: no password supplied", missing.MessageText);
    }

    /// <summary>
    /// Asserts that an environment names the cluster's password file and holds no password.
    /// </summary>
    private static void AssertHoldsNoPassword(string[] environment, PostgresTestCluster cluster, string password)
    {
        Assert.Contains("PGPASSFILE=" + cluster.PasswordFilePath, environment);
        Assert.DoesNotContain(static entry => entry.StartsWith("PGPASSWORD=", StringComparison.OrdinalIgnoreCase), environment);
        Assert.DoesNotContain(entry => entry.Contains(password, StringComparison.Ordinal), environment);
    }

    private static bool BuildChain(X509Certificate2 certificate, PostgresTestCertificateAuthority authority)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(authority.Certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(certificate);
    }

    private static bool Causes<T>(Exception error)
        where T : Exception
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is T)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads a file's owner and permission bits as another account, which can see into its private data directory.
    /// </summary>
    private static async Task<string> StatAsAsync(string account, string path, CancellationToken token)
    {
        string[] format = OperatingSystem.IsMacOS() ? ["-f", "%Su %Lp"] : ["-c", "%U %a"];
        ProcessResult result = await ProcessRunner.RunAsync("sudo", ["-n", "-u", account, "--", "stat", .. format, "--", path],
            new Dictionary<string, string?>(), token, workingDirectory: "/");
        Assert.AreEqual(0, result.ExitCode, result.StandardError);
        return result.StandardOutput.Trim();
    }

    /// <summary>
    /// Waits for the server to log a line, since the server can report a rejected connection after its client has seen it.
    /// </summary>
    private static async Task<string> WaitForLogAsync(PostgresTestCluster cluster, string text, CancellationToken token)
    {
        string log = cluster.ReadServerLog();
        for (int attempt = 0; attempt < 100 && !log.Contains(text, StringComparison.Ordinal); attempt++)
        {
            await Task.Delay(100, token);
            log = cluster.ReadServerLog();
        }

        return log;
    }

    /// <summary>
    /// Formats libpq connection settings, quoting each value.
    /// </summary>
    private static string Conninfo(params (string Name, string Value)[] settings)
        => string.Join(' ', settings.Select(static setting => setting.Name + "='" +
            setting.Value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'"));

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token, string? conninfo = null)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        if (conninfo is not null)
        {
            command.Parameters.AddWithValue("connection", conninfo);
        }

        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(token));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
