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
            PostgreSqlConfiguration = defaults.PostgreSqlConfiguration,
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
        PostgresException refused = await Assert.ThrowsExactlyAsync<PostgresException>(() => cluster.OpenConnectionAsync(token));
        Assert.AreEqual(PostgresErrorCodes.CannotConnectNow, refused.SqlState);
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
