using System.Diagnostics;
using System.Text.RegularExpressions;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Reads, rejects and holds logins from a managed <c>ClientAuthentication_hook</c> in the published
/// <c>ankus_authentication</c> test extension, and names latch waits with custom wait events.
/// </summary>
/// <param name="context">The current cancellation and diagnostic context.</param>
/// <remarks>
/// The cluster preloads the test extension and then the hooks sample, whose hook PostgreSQL calls first and which
/// chains to the test extension's. The tests share the hook's hold and the server's settings, so they run one at a time.
/// </remarks>
[TestClass]
[DoNotParallelize]
public sealed partial class ClientAuthenticationTests(TestContext context)
{
    private const string Restart = "all server processes terminated; reinitializing";

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(60);

    private static PostgresTestCluster? s_cluster;
    private static int s_major;

    /// <summary>
    /// Starts the cluster with both hooks preloaded, installs the extension and creates the roles the tests log in as.
    /// </summary>
    /// <param name="context">The class initialization context.</param>
    /// <returns>A task that completes when the cluster is ready.</returns>
    [ClassInitialize]
    public static async Task InitializeAsync(TestContext context)
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        PostgresTestClusterOptions options = new()
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration,
                "shared_preload_libraries = 'Ankus.AuthenticationExtension, Ankus.Examples.Hooks'"],
        };
        s_cluster = await PostgresTestCluster.StartAsync(options, token);
        await using NpgsqlConnection connection = await s_cluster.OpenConnectionAsync(token);
        s_major = await ScalarAsync<int>(connection, "SELECT current_setting('server_version_num')::integer / 10000", token);
        await ExecuteAsync(connection, """
            CREATE EXTENSION ankus_authentication;
            CREATE ROLE ankus_auth_plain LOGIN;
            CREATE ROLE ankus_auth_other LOGIN;
            CREATE ROLE ankus_auth_granted;
            GRANT ankus_auth_granted TO ankus_auth_plain;
            """, token);
        if (s_major >= 15)
        {
            await ExecuteAsync(connection, "GRANT SET ON PARAMETER ankus_authentication.skip_hold TO ankus_auth_granted", token);
        }
    }

    /// <summary>
    /// Stops the cluster after every test.
    /// </summary>
    /// <returns>A task that completes after shutdown.</returns>
    [ClassCleanup]
    public static async Task CleanupAsync()
    {
        if (s_cluster is not null)
        {
            await s_cluster.DisposeAsync();
        }
    }

    private static PostgresTestCluster Cluster => s_cluster ?? throw new InvalidOperationException("The cluster has not started.");

    /// <summary>
    /// The hook runs once for each login, after the hooks sample's hook, which PostgreSQL calls first, chains to it. It
    /// reads the client's fields from <c>Port</c>, laid out from the selected headers, and its startup packet options.
    /// </summary>
    [TestMethod]
    public async Task HookReadsTheClientAndRunsThroughTheChain()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        Assert.IsFalse(await ScalarAsync<bool>(observer, "SELECT auth_hook_is_first()", token));
        long before = await ScalarAsync<long>(observer, "SELECT auth_logins()", token);
        await using NpgsqlConnection client = await OpenAsync(observer, "ankus-auth-inspect", token, options: "-c ankus_authentication.note=on");
        Assert.AreEqual(before + 1, await ScalarAsync<long>(observer, "SELECT auth_logins()", token));
        string login = await ScalarAsync<string>(client, "SELECT auth_login()", token);
        Match protocol = ProtocolPattern().Match(login);
        Assert.IsTrue(protocol.Success, login);
        Assert.AreEqual(
            $"user={client.UserName} database={client.Database} application=ankus-auth-inspect options=-c ankus_authentication.note=on " +
            "status=0 remote=127.0.0.1 family=2 protocol=3.0 method=uaTrust guc=ankus-auth-inspect",
            login.Replace(protocol.Value, "protocol=3.0", StringComparison.Ordinal));
        Assert.AreEqual("on", await ScalarAsync<string>(client, "SELECT current_setting('ankus_authentication.note')", token));
        Assert.AreEqual("ankus-auth-inspect", await ScalarAsync<string>(client, "SELECT current_setting('application_name')", token));
    }

    /// <summary>
    /// An exception from the hook ends the login with its SQLSTATE, message, detail and hint, raised as FATAL after the
    /// managed frames unwind. A backend error from a call the hook makes, and one that crosses the sample's hook on its
    /// way out, keep theirs. The backend exits normally, and the server keeps accepting logins.
    /// </summary>
    /// <param name="application">The application name that selects the failure.</param>
    /// <param name="sqlState">The expected SQLSTATE.</param>
    /// <param name="message">The expected message.</param>
    [TestMethod]
    [DataRow("ankus-auth-reject", "57P03", "the authentication hook holds this login")]
    [DataRow("ankus-auth-managed", "38000", "The authentication hook failed.")]
    [DataRow("ankus-auth-native", "42704", "role \"ankus_auth_missing_role\" does not exist")]
    public async Task HookErrorsEndTheLoginWithTheirSqlState(string application, string sqlState, string message)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        DateTime started = await ScalarAsync<DateTime>(observer, "SELECT pg_postmaster_start_time()", token);
        long before = await ScalarAsync<long>(observer, "SELECT auth_logins()", token);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => OpenAsync(observer, application, token));
            Assert.AreEqual("FATAL", error.Severity);
            Assert.AreEqual(sqlState, error.SqlState);
            Assert.AreEqual(message, error.MessageText);
            Assert.AreEqual(sqlState == "57P03" ? "The hook rejected the login." : null, error.Detail);
            Assert.AreEqual(sqlState == "57P03" ? "Connect again later." : null, error.Hint);
        }

        Assert.AreEqual(before + 2, await ScalarAsync<long>(observer, "SELECT auth_logins()", token));
        await using NpgsqlConnection next = await OpenAsync(observer, "ankus-auth-inspect", token);
        Assert.AreEqual(1, await ScalarAsync<int>(next, "SELECT 1", token));
        Assert.AreEqual(started, await ScalarAsync<DateTime>(observer, "SELECT pg_postmaster_start_time()", token));
        string log = Cluster.ReadServerLog();
        Assert.Contains($"FATAL:  {message}", log);
        Assert.DoesNotContain(Restart, log);
    }

    /// <summary>
    /// The hook holds a login on its latch until the hold ends, under a custom wait event from PostgreSQL 17, which
    /// <c>pg_stat_activity</c> shows for the authenticating backend from 18 on. The released login then starts its
    /// session in the same process.
    /// </summary>
    [TestMethod]
    public async Task HookWaitsOnItsLatchUntilReleased()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        await ExecuteAsync(observer, "SELECT auth_hold()", token);
        Task<NpgsqlConnection> held = OpenAsync(observer, "ankus-auth-hold", token);
        try
        {
            await WaitForAsync(observer, "SELECT auth_held() <> 0", token);
            int process = await ScalarAsync<int>(observer, "SELECT auth_held()", token);
            string expected = s_major >= 17 ? "AnkusAuthenticationHold" : "Extension";
            if (s_major >= 18)
            {
                await WaitForAsync(observer, $"""
                    SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid = {process} AND state = 'starting'
                        AND wait_event_type = 'Extension' AND wait_event = '{expected}')
                    """, token);
            }
            else
            {
                Assert.IsFalse(await ScalarAsync<bool>(observer, $"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid = {process})", token));
            }

            if (s_major >= 17)
            {
                Assert.IsTrue(await ScalarAsync<bool>(observer,
                    $"SELECT EXISTS(SELECT FROM pg_wait_events WHERE type = 'Extension' AND name = '{expected}')", token));
            }

            Assert.IsFalse(held.IsCompleted);
            Assert.IsTrue(await ScalarAsync<bool>(observer, "SELECT auth_release()", token));
            await using NpgsqlConnection connection = await held;
            Assert.AreEqual(process, connection.ProcessID);
            Assert.Contains("application=ankus-auth-hold", await ScalarAsync<string>(connection, "SELECT auth_login()", token));
        }
        finally
        {
            await ExecuteAsync(observer, "SELECT auth_release()", token);
        }
    }

    /// <summary>
    /// <c>authentication_timeout</c> ends a login the hook still holds: the wait processes the interrupt and PostgreSQL
    /// ends the backend without telling the client, as it does for any login that takes too long.
    /// </summary>
    [TestMethod]
    public async Task AuthenticationTimeoutEndsAHeldLogin()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        DateTime started = await ScalarAsync<DateTime>(observer, "SELECT pg_postmaster_start_time()", token);
        await ExecuteAsync(observer, "ALTER SYSTEM SET authentication_timeout = '2s'", token);
        await ExecuteAsync(observer, "SELECT pg_reload_conf()", token);
        try
        {
            await WaitForAsync(observer, "SELECT current_setting('authentication_timeout') = '2s'", token, fresh: true);
            await ExecuteAsync(observer, "SELECT auth_hold()", token);
            long began = Stopwatch.GetTimestamp();
            NpgsqlException error = await Assert.ThrowsAsync<NpgsqlException>(() => OpenAsync(observer, "ankus-auth-hold", token));
            Assert.IsNotInstanceOfType<PostgresException>(error);
            Assert.IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(1.5), Stopwatch.GetElapsedTime(began));
            string log = Cluster.ReadServerLog();
            Assert.Contains("FATAL:  canceling authentication due to timeout", log);
            Assert.DoesNotContain(Restart, log);
        }
        finally
        {
            await ExecuteAsync(observer, "SELECT auth_release()", token);
            await ExecuteAsync(observer, "ALTER SYSTEM RESET authentication_timeout", token);
            await ExecuteAsync(observer, "SELECT pg_reload_conf()", token);
        }

        await WaitForAsync(observer, "SELECT current_setting('authentication_timeout') = '1min'", token, fresh: true);
        Assert.AreEqual(started, await ScalarAsync<DateTime>(observer, "SELECT pg_postmaster_start_time()", token));
    }

    /// <summary>
    /// During authentication the hook finds the role, reads its attributes and checks membership, which use shared
    /// catalogs. A parameter check passes for a superuser without a catalog read and otherwise raises a recoverable
    /// error, as relation checks do, because PostgreSQL has not selected a database yet. The current user does not
    /// exist until the session starts.
    /// </summary>
    /// <param name="superuser">Whether the client logs in as the superuser.</param>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RoleChecksBeforeTheDatabaseIsSelected(bool superuser)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        string user = superuser ? observer.UserName! : "ankus_auth_plain";
        await using NpgsqlConnection client = await OpenAsync(observer, "ankus-auth-role", token, user);
        string set = s_major < 15 ? "0A000" : superuser ? "true" : "55000";
        Assert.EndsWith($" superuser={(superuser ? "True" : "False")} name={user} member=True set={set} table=55000 current=55000",
            await ScalarAsync<string>(client, "SELECT auth_login()", token));
        string? error = await ScalarAsync<object>(client, "SELECT auth_parameter_error()", token) as string;
        if (s_major < 15)
        {
            Assert.AreEqual("0A000|parameter privileges need PostgreSQL 15 or later||", error);
        }
        else if (superuser)
        {
            Assert.IsNull(error);
        }
        else
        {
            Assert.AreEqual(
                "55000|parameter privileges of a role that is not a superuser cannot be checked before the process selects a database|" +
                "PostgreSQL opens pg_parameter_acl through the pg_class of the selected database.|" +
                "PostgreSQL checks SET on a superuser context parameter itself when it applies startup options after authentication.",
                error);

            // With a database selected, the same role has the privilege through its membership.
            Assert.IsTrue(await ScalarAsync<bool>(client, "SELECT has_parameter_privilege('ankus_authentication.skip_hold', 'SET')", token));
        }
    }

    /// <summary>
    /// A hook that trusts a startup option for a <c>superuser</c> context parameter lets PostgreSQL check who may set
    /// it. The hook skips its hold when the option asks, and PostgreSQL applies the option after it selects the database,
    /// ending the login of a role without <c>SET</c> on the parameter. From PostgreSQL 15 a member of a role granted
    /// <c>SET</c> may set it; before 15 only superusers may.
    /// </summary>
    /// <param name="user">The role that logs in, or <c>superuser</c> for the cluster's superuser.</param>
    [TestMethod]
    [DataRow("superuser")]
    [DataRow("ankus_auth_plain")]
    [DataRow("ankus_auth_other")]
    public async Task PostgresChecksTheStartupOptionAfterTheHook(string user)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        await ExecuteAsync(observer, "SELECT auth_hold()", token);
        try
        {
            long before = await ScalarAsync<long>(observer, "SELECT auth_logins()", token);
            Task<NpgsqlConnection> login = OpenAsync(observer, "ankus-auth-hold", token, user == "superuser" ? null : user,
                "-c ankus_authentication.skip_hold=on");
            if (user == "superuser" || (user == "ankus_auth_plain" && s_major >= 15))
            {
                await using NpgsqlConnection client = await login;
                Assert.AreEqual("on", await ScalarAsync<string>(client, "SELECT current_setting('ankus_authentication.skip_hold')", token));
            }
            else
            {
                PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => login);
                Assert.AreEqual("FATAL", error.Severity);
                Assert.AreEqual("42501", error.SqlState);
                Assert.AreEqual("permission denied to set parameter \"ankus_authentication.skip_hold\"", error.MessageText);
            }

            Assert.AreEqual(before + 1, await ScalarAsync<long>(observer, "SELECT auth_logins()", token));
            Assert.AreEqual(0, await ScalarAsync<int>(observer, "SELECT auth_held()", token));
        }
        finally
        {
            await ExecuteAsync(observer, "SELECT auth_release()", token);
        }
    }

    /// <summary>
    /// From PostgreSQL 17 a custom wait event has the same value in every session that registers its name, shows in
    /// <c>pg_wait_events</c>, and names a latch wait in <c>pg_stat_activity</c>. Earlier versions refuse registration,
    /// and every version can wait as <c>Extension</c>. Registration while PostgreSQL loads
    /// <c>shared_preload_libraries</c> is refused, as the postmaster has no shared memory yet.
    /// </summary>
    [TestMethod]
    public async Task CustomWaitEventsNameLatchWaits()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        Assert.AreEqual(s_major >= 17
            ? "55000: custom wait events cannot be registered while PostgreSQL loads shared_preload_libraries"
            : "0A000: custom wait events need PostgreSQL 17 or later",
            await ScalarAsync<string>(backend, "SELECT auth_preload_registration()", token));
        await WaitAsync(observer, backend, "NULL", "Extension", token);
        if (s_major < 17)
        {
            PostgresException refused = await Assert.ThrowsExactlyAsync<PostgresException>(
                () => ScalarAsync<long>(backend, "SELECT auth_register_wait_event('AnkusWaitProbe')", token));
            Assert.AreEqual("0A000", refused.SqlState);
            Assert.AreEqual("custom wait events need PostgreSQL 17 or later", refused.MessageText);
            Assert.AreEqual(1, await ScalarAsync<int>(backend, "SELECT 1", token));
            return;
        }

        long probe = await ScalarAsync<long>(backend, "SELECT auth_register_wait_event('AnkusWaitProbe')", token);
        Assert.AreEqual(7L, probe >> 24);
        Assert.AreNotEqual(0x07000000L, probe);
        Assert.AreEqual(probe, await ScalarAsync<long>(backend, "SELECT auth_register_wait_event('AnkusWaitProbe')", token));
        Assert.AreEqual(probe, await ScalarAsync<long>(observer, "SELECT auth_register_wait_event('AnkusWaitProbe')", token));
        Assert.AreNotEqual(probe, await ScalarAsync<long>(observer, "SELECT auth_register_wait_event('ankuswaitprobe')", token));
        Assert.IsTrue(await ScalarAsync<bool>(observer,
            "SELECT EXISTS(SELECT FROM pg_wait_events WHERE type = 'Extension' AND name = 'AnkusWaitProbe')", token));
        await WaitAsync(observer, backend, "'AnkusWaitProbe'", "AnkusWaitProbe", token);

        string longest = new('x', 63);
        Assert.AreNotEqual(probe, await ScalarAsync<long>(backend, $"SELECT auth_register_wait_event('{longest}')", token));

        // Npgsql closes a connection after an XX000 error, so PL/pgSQL catches it in the same backend.
        await ErrorTrap.InstallAsync(backend, null, token);
        Assert.AreEqual("XX000: cannot use custom wait event string longer than 63 characters",
            await ErrorTrap.RunAsync(backend, null, $"SELECT auth_register_wait_event('{longest}x')", token));
        Assert.AreEqual(1, await ScalarAsync<int>(backend, "SELECT 1", token));
    }

    /// <summary>
    /// A latch wait under the default value, which names no wait event, is refused before it waits.
    /// </summary>
    [TestMethod]
    public async Task DefaultWaitEventIsRefused()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        PostgresException refused = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => ScalarAsync<bool>(backend, "SELECT auth_wait_default()", token));
        Assert.Contains("The wait event has no value.", refused.MessageText);
        Assert.AreEqual(1, await ScalarAsync<int>(backend, "SELECT 1", token));
    }

    /// <summary>
    /// Waits on the backend's latch under an event until the observer sees it, then wakes the backend.
    /// </summary>
    private static async Task WaitAsync(NpgsqlConnection observer, NpgsqlConnection backend, string name, string waitEvent,
        CancellationToken token)
    {
        Task<bool> wait = ScalarAsync<bool>(backend, $"SELECT auth_wait({name}, NULL)", token);
        await WaitForAsync(observer, $"""
            SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid = {backend.ProcessID} AND wait_event_type = 'Extension'
                AND wait_event = '{waitEvent}')
            """, token);
        Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT auth_wake({backend.ProcessID})", token));
        Assert.IsTrue(await wait);
    }

    /// <summary>
    /// Opens a login with an application name, and optionally another user and startup options.
    /// </summary>
    private static async Task<NpgsqlConnection> OpenAsync(NpgsqlConnection template, string application, CancellationToken token,
        string? user = null, string? options = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(template.ConnectionString)
        {
            ApplicationName = application,
            Pooling = false,
            Timeout = (int)s_deadline.TotalSeconds,

            // With GSS encryption preferred, Npgsql logs in again without it after a login fails.
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        if (user is not null)
        {
            builder.Username = user;
        }

        if (options is not null)
        {
            builder.Options = options;
        }

        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task WaitForAsync(NpgsqlConnection observer, string sql, CancellationToken token, bool fresh = false)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            bool done;
            if (fresh)
            {
                // A reloaded setting reaches a new backend at once, and an existing one only between commands.
                await using NpgsqlConnection connection = await OpenAsync(observer, "ankus-auth-observer", token);
                done = await ScalarAsync<bool>(connection, sql, token);
            }
            else
            {
                done = await ScalarAsync<bool>(observer, sql, token);
            }

            if (done)
            {
                return;
            }

            if (Stopwatch.GetElapsedTime(started) > s_deadline)
            {
                Assert.Fail($"Timed out waiting for: {sql}");
            }

            await Task.Delay(20, token);
        }
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(token));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    [GeneratedRegex(@"protocol=3\.\d+")]
    private static partial Regex ProtocolPattern();
}
