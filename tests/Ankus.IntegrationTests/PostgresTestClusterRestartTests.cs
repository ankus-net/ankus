using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Stops test clusters in each shutdown mode and starts them again on the same data directory and port.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterRestartTests(TestContext context)
{
    private const string Recovery = "database system was not properly shut down; automatic recovery in progress";
    private const string ShutDownAt = "database system was shut down at";

    /// <summary>
    /// An immediate shutdown ends the server without a checkpoint. The next start recovers from the write-ahead log on
    /// the same data directory and port, keeping committed rows and losing the open transaction's.
    /// </summary>
    [TestMethod]
    public async Task ImmediateShutdownKeepsCommittedTransactions()
    {
        CancellationToken token = context.CancellationToken;
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(
            await IntegrationEnvironment.CreateOptionsAsync(token), token);
        int port = cluster.Port;
        string data = cluster.DataDirectory;
        DateTime started;
        await using (NpgsqlConnection connection = await cluster.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, "CREATE TABLE kept (id integer); INSERT INTO kept VALUES (1), (2);", token);
            started = await ScalarAsync<DateTime>(connection, "SELECT pg_postmaster_start_time()", token);
            await ExecuteAsync(connection, "BEGIN; INSERT INTO kept VALUES (3);", token);
            await cluster.StopAsync(PostgresShutdownMode.Immediate, token);
            await Assert.ThrowsAsync<NpgsqlException>(() => ExecuteAsync(connection, "COMMIT", token));
        }

        await Assert.ThrowsAsync<NpgsqlException>(() => cluster.OpenConnectionAsync(token));
        Assert.DoesNotContain(Recovery, cluster.ReadServerLog());
        await cluster.StartAsync(token);
        Assert.AreEqual(port, cluster.Port);
        Assert.AreEqual(data, cluster.DataDirectory);
        await using NpgsqlConnection recovered = await cluster.OpenConnectionAsync(token);
        Assert.AreEqual("1,2", await ScalarAsync<string>(recovered, "SELECT string_agg(id::text, ',' ORDER BY id) FROM kept", token));
        Assert.IsGreaterThan(started, await ScalarAsync<DateTime>(recovered, "SELECT pg_postmaster_start_time()", token));
        // PostgreSQL reports the directory with forward slashes on Windows.
        Assert.AreEqual(data, Path.GetFullPath(await ScalarAsync<string>(recovered, "SHOW data_directory", token)));
        Assert.Contains(Recovery, cluster.ReadServerLog());
    }

    /// <summary>
    /// A fast shutdown checkpoints, so the next start needs no recovery. A smart shutdown waits for connected clients and
    /// refuses new ones; when it times out, a fast stop still ends the server.
    /// </summary>
    [TestMethod]
    public async Task FastAndSmartShutdownsStopCleanly()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, "log_error_verbosity = verbose"],
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        }, token);
        await using (NpgsqlConnection connection = await cluster.OpenConnectionAsync(token))
        {
            await ExecuteAsync(connection, "CREATE TABLE kept AS SELECT 1 AS id", token);
        }

        await cluster.StopAsync(cancellationToken: token);
        await cluster.StartAsync(token);
        await cluster.StopAsync(PostgresShutdownMode.Smart, token);
        await cluster.StartAsync(token);
        Assert.DoesNotContain(Recovery, cluster.ReadServerLog());

        await using NpgsqlConnection open = await cluster.OpenConnectionAsync(token);
        InvalidOperationException timedOut = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => cluster.StopAsync(PostgresShutdownMode.Smart, token));
        Assert.Contains("server does not shut down", timedOut.Message);
        Assert.AreEqual("the database system is shutting down",
            await RejectedLogins.AssertAsync(cluster, () => cluster.OpenConnectionAsync(token), PostgresErrorCodes.CannotConnectNow, token));
        Assert.AreEqual(1, await ScalarAsync<int>(open, "SELECT id FROM kept", token));
        await cluster.StopAsync(PostgresShutdownMode.Fast, token);
        await cluster.StartAsync(token);
        await using NpgsqlConnection again = await cluster.OpenConnectionAsync(token);
        Assert.AreEqual(1, await ScalarAsync<int>(again, "SELECT id FROM kept", token));
        Assert.DoesNotContain(Recovery, cluster.ReadServerLog());
    }

    /// <summary>
    /// Stopping a stopped server, starting a running one and overlapping calls fail without changing the server, and a
    /// stopped cluster's disposal removes its data and keeps its log.
    /// </summary>
    [TestMethod]
    public async Task StopAndStartFollowTheServerState()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(await IntegrationEnvironment.CreateOptionsAsync(token), token);
        await using (cluster)
        {
            InvalidOperationException running = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cluster.StartAsync(token));
            Assert.AreEqual("The cluster's server is already running.", running.Message);
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => cluster.StopAsync((PostgresShutdownMode)3, token));
            Task stopping = cluster.StopAsync(cancellationToken: token);
            InvalidOperationException overlapping = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cluster.StartAsync(token));
            Assert.AreEqual("Another stop or start of this cluster has not finished.", overlapping.Message);
            await stopping;
            InvalidOperationException stopped = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => cluster.StopAsync(cancellationToken: token));
            Assert.AreEqual("The cluster's server is not running.", stopped.Message);
            Assert.IsTrue(File.Exists(Path.Join(cluster.DataDirectory, "PG_VERSION")));
        }

        Assert.IsFalse(Directory.Exists(cluster.DataDirectory));
        Assert.Contains("database system is shut down", await File.ReadAllTextAsync(cluster.LogFilePath, token));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => cluster.StartAsync(token));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => cluster.StopAsync(cancellationToken: token));
    }

    /// <summary>
    /// A stopped cluster keeps its port bound without listening, so connections are refused and a bind without address
    /// reuse fails, and the next start in every shutdown mode serves the same port again. Disposal releases the port.
    /// </summary>
    [TestMethod]
    public async Task StoppedClustersHoldTheirPorts()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(await IntegrationEnvironment.CreateOptionsAsync(token), token);
        int port = cluster.Port;
        await using (cluster)
        {
            foreach (PostgresShutdownMode mode in Enum.GetValues<PostgresShutdownMode>())
            {
                await cluster.StopAsync(mode, token);
                await AssertHeldAsync(port, mode.ToString(), token);
                await cluster.StartAsync(token);
                await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
                Assert.AreEqual(port.ToString(CultureInfo.InvariantCulture), await ScalarAsync<string>(connection, "SHOW port", token));
            }

            await cluster.StopAsync(cancellationToken: token);
        }

        await WaitForReleaseAsync(port, token);
    }

    /// <summary>
    /// A hold whose port another socket has keeps trying, and once the port is free it binds it, refuses connections and
    /// fails a bind without address reuse. Disposal releases the port.
    /// </summary>
    [TestMethod]
    public async Task HoldsBindTheirPortsOnceFree()
    {
        CancellationToken token = context.CancellationToken;
        int port;
        StoppedPortHold hold;
        using (var taken = new TcpListener(IPAddress.Loopback, 0))
        {
            taken.Start();
            port = ((IPEndPoint)taken.LocalEndpoint).Port;
            hold = StoppedPortHold.Create(port);
            await Task.Delay(300, token);
            Assert.IsFalse(hold.IsBound);
        }

        using (hold)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            while (!hold.IsBound)
            {
                await Task.Delay(50, limit.Token);
            }

            await AssertHeldAsync(port, "retried hold", token);
            if (OperatingSystem.IsMacOS())
            {
                // The macOS hold is a connection, which a listener from the same account that allows address reuse can
                // bind beside.
                using var beside = new TcpListener(IPAddress.Loopback, port);
                beside.Start();
            }
        }

        await WaitForReleaseAsync(port, token);
    }

    /// <summary>
    /// A first start that runs out of time while <c>pg_ctl</c> waits for the server fails with the server log, and the
    /// failed cluster's data directory is removed. The server waits in archive recovery for a
    /// <c>restore_command</c> that the test releases, and the cleanup shuts it down without leaving a process or its
    /// shared memory behind.
    /// </summary>
    [TestMethod]
    public async Task StartsThatRunOutOfTimeReportTheLog()
    {
        CancellationToken token = context.CancellationToken;
        DirectoryInfo gate = Directory.CreateTempSubdirectory("ankus-restore-");
        try
        {
            var clock = new ManualTimeProvider();
            PostgresTestClusterOptions options = WithRestoreGate(await IntegrationEnvironment.CreateOptionsAsync(token), gate.FullName, clock);
            PostgresTestCluster? attempt = null;
            Task<PostgresTestCluster> starting = PostgresTestCluster.StartAsync(options, (cluster, _) =>
            {
                attempt = cluster;
                File.WriteAllText(Path.Join(cluster.DataDirectory, "recovery.signal"), string.Empty);
            }, token);
            await WaitForRestoreAsync(gate.FullName, starting, token);
            Assert.IsNotNull(attempt);
            using ServerFootprint footprint = ServerFootprint.Read(attempt.DataDirectory);
            Assert.AreEqual(1, clock.Expire());
            await File.WriteAllTextAsync(Path.Join(gate.FullName, "release"), string.Empty, token);
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => starting);
            AssertStartupTimeout(error, options, attempt.LogFilePath);
            Assert.IsFalse(Directory.Exists(attempt.DataDirectory));
            await footprint.AssertGoneAsync(attempt, token);
        }
        finally
        {
            gate.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A restart that runs out of time while <c>pg_ctl</c> waits for the server fails with the server log, and the
    /// cluster's disposal still shuts the server down without leaving a process or its shared memory behind. The
    /// caller's token was never canceled.
    /// </summary>
    [TestMethod]
    public async Task RestartsThatRunOutOfTimeReportTheLog()
    {
        CancellationToken token = context.CancellationToken;
        DirectoryInfo gate = Directory.CreateTempSubdirectory("ankus-restore-");
        try
        {
            var clock = new ManualTimeProvider();
            PostgresTestClusterOptions options = WithRestoreGate(await IntegrationEnvironment.CreateOptionsAsync(token), gate.FullName, clock);
            PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(options, token);
            await using (cluster)
            {
                await File.WriteAllTextAsync(Path.Join(cluster.DataDirectory, "recovery.signal"), string.Empty, token);
                await cluster.StopAsync(cancellationToken: token);
                Task restarting = cluster.StartAsync(token);
                await WaitForRestoreAsync(gate.FullName, restarting, token);
                using ServerFootprint footprint = ServerFootprint.Read(cluster.DataDirectory);
                Assert.AreEqual(1, clock.Expire());
                await File.WriteAllTextAsync(Path.Join(gate.FullName, "release"), string.Empty, token);
                InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => restarting);
                AssertStartupTimeout(error, options, cluster.LogFilePath);
                Assert.IsFalse(token.IsCancellationRequested);
                await cluster.DisposeAsync();
                await footprint.AssertGoneAsync(cluster, token);
            }

            Assert.IsFalse(Directory.Exists(cluster.DataDirectory));
        }
        finally
        {
            gate.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A first start canceled while the postmaster is still reading its configuration, before it has written
    /// <c>postmaster.pid</c>, returns only once that server can be found, and the cleanup then shuts it down without
    /// leaving a process or its shared memory behind.
    /// </summary>
    [TestMethod]
    public async Task FirstStartsCanceledBeforeThePidFileShutTheServerDown()
    {
        CancellationToken token = context.CancellationToken;
        await using ConfigurationGate gate = await ConfigurationGate.CreateAsync(token);
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        var options = new PostgresTestClusterOptions
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, gate.Setting],
        };
        using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
        PostgresTestCluster? attempt = null;
        Task<PostgresTestCluster> starting = PostgresTestCluster.StartAsync(options, (cluster, _) => attempt = cluster, canceling.Token);
        await gate.WaitForServerAsync(starting, token);
        await canceling.CancelAsync();
        await AssertStartWaitsAsync(starting, token);
        gate.Release();
        await Assert.ThrowsAsync<OperationCanceledException>(() => starting);
        Assert.IsNotNull(attempt);
        Assert.IsFalse(Directory.Exists(attempt.DataDirectory));
        using ServerFootprint footprint = ServerFootprint.FromLog(attempt);
        await footprint.AssertGoneAsync(attempt, token);
    }

    /// <summary>
    /// A restart canceled before the postmaster has written <c>postmaster.pid</c> returns only once that server can be
    /// found, so a stop finds it running and shuts it down without leaving a process or its shared memory behind.
    /// </summary>
    [TestMethod]
    public async Task RestartsCanceledBeforeThePidFileLeaveTheServerToStop()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions options = await IntegrationEnvironment.CreateOptionsAsync(token);
        PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(options, token);
        await using (cluster)
        {
            await cluster.StopAsync(cancellationToken: token);
            await using ConfigurationGate gate = await ConfigurationGate.CreateAsync(token);
            await File.AppendAllTextAsync(Path.Join(cluster.DataDirectory, "postgresql.auto.conf"), gate.Setting + "\n", token);
            using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task restarting = cluster.StartAsync(canceling.Token);
            await gate.WaitForServerAsync(restarting, token);
            await canceling.CancelAsync();
            await AssertStartWaitsAsync(restarting, token);
            gate.Release();
            await Assert.ThrowsAsync<OperationCanceledException>(() => restarting);
            using ServerFootprint footprint = ServerFootprint.Read(cluster.DataDirectory);
            await cluster.StopAsync(cancellationToken: token);
            await footprint.AssertGoneAsync(cluster, token);
        }

        Assert.IsFalse(Directory.Exists(cluster.DataDirectory));
    }

    /// <summary>
    /// Asserts that a canceled start keeps waiting while its server is held before it writes <c>postmaster.pid</c>.
    /// </summary>
    private static async Task AssertStartWaitsAsync(Task starting, CancellationToken token)
    {
        Task finished = await Task.WhenAny(starting, Task.Delay(TimeSpan.FromSeconds(1), token));
        Assert.AreNotSame(starting, finished, "The canceled start returned before its server wrote postmaster.pid.");
    }

    /// <summary>
    /// Copies the environment's cluster settings with a <c>restore_command</c> that marks that it has started and waits
    /// for a release file, and with a clock the test expires. Without <c>recovery.signal</c> the command never runs.
    /// </summary>
    private static PostgresTestClusterOptions WithRestoreGate(PostgresTestClusterOptions defaults, string gate, TimeProvider clock)
    {
        string restoring = Path.Join(gate, "restoring");
        string release = Path.Join(gate, "release");
        // PostgreSQL runs the command with the data directory as the working directory, through cmd on Windows, and
        // replaces %% with %.
        string command = OperatingSystem.IsWindows()
            ? $"type nul > \"{restoring}\" & for /l %%i in (0,0,1) do @if exist \"{release}\" (exit 1) else (ping -n 2 127.0.0.1 > nul)"
            : $"touch '{restoring}'; while [ ! -f '{release}' ]; do sleep 0.1; done; exit 1";
        string setting = "restore_command = '" +
            command.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";
        return new PostgresTestClusterOptions
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, setting],
            TimeProvider = clock,
        };
    }

    /// <summary>
    /// Waits until the server runs its <c>restore_command</c>, failing if startup ends first.
    /// </summary>
    private static async Task WaitForRestoreAsync(string gate, Task startup, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        while (!File.Exists(Path.Join(gate, "restoring")))
        {
            if (startup.IsCompleted)
            {
                await startup;
                Assert.Fail("Startup finished before the server ran restore_command.");
            }

            await Task.Delay(50, limit.Token);
        }
    }

    /// <summary>
    /// Checks a startup timeout's message and the log it carries, which must reach the last start's shutdown checkpoint.
    /// PostgreSQL logs that checkpoint before it runs <c>restore_command</c> to look for a newer timeline, and logs that
    /// archive recovery is starting only after the command returns.
    /// </summary>
    private static void AssertStartupTimeout(InvalidOperationException error, PostgresTestClusterOptions options, string logPath)
    {
        string header = $"PostgreSQL startup exceeded StartupTimeout ({options.StartupTimeout}).\nLog: {logPath}\n";
        Assert.StartsWith(header, error.Message);
        string log = error.Message[header.Length..];
        int start = log.LastIndexOf("starting PostgreSQL", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start);
        Assert.Contains(ShutDownAt, log[start..]);
        Assert.IsInstanceOfType<OperationCanceledException>(error.InnerException);
    }

    /// <summary>
    /// Waits until a listener can take a released port. A process that another test starts while a socket closes keeps
    /// a copy of it until its new program runs, so the port stays bound for that moment.
    /// </summary>
    private static async Task WaitForReleaseAsync(int port, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!TryListen(port))
        {
            await Task.Delay(20, limit.Token);
        }
    }

    private static bool TryListen(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks that a port is held: connections are refused and a bind without address reuse fails, the check macOS
    /// makes for an automatic bind. Except on macOS, a listener that allows address reuse fails too; macOS lets one from
    /// the same account bind beside the hold's connected socket, which <see cref="HoldsBindTheirPortsOnceFree"/> checks.
    /// </summary>
    private static async Task AssertHeldAsync(int port, string because, CancellationToken token)
    {
        using (var client = new TcpClient())
        {
            SocketException refused = await Assert.ThrowsAsync<SocketException>(
                () => client.ConnectAsync(IPAddress.Loopback, port, token).AsTask());
            Assert.AreEqual(SocketError.ConnectionRefused, refused.SocketErrorCode, because);
        }

        // .NET sets SO_REUSEADDR on Unix only for sockets created as TCP, so this one binds without it.
        using (var plain = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Unspecified))
        {
            SocketException taken = Assert.ThrowsExactly<SocketException>(() => plain.Bind(new IPEndPoint(IPAddress.Loopback, port)));
            Assert.AreEqual(SocketError.AddressAlreadyInUse, taken.SocketErrorCode, because);
        }

        if (!OperatingSystem.IsMacOS())
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            SocketException listening = Assert.ThrowsExactly<SocketException>(listener.Start);
            Assert.AreEqual(SocketError.AddressAlreadyInUse, listening.SocketErrorCode, because);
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
}
