using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Executes the ported pgrx <c>parallel_scan_lwlock</c> example: a parallel custom scan whose processes claim rows under
/// a lightweight lock in the scan's dynamic shared memory.
/// </summary>
/// <param name="context">The current cancellation and diagnostic context.</param>
[TestClass]
public sealed class ParallelScanLwLockTests(TestContext context)
{
    /// <summary>
    /// Parallel workers claim every integer exactly once under the lock, the leader takes none when it doesn't
    /// participate, and a rescan, which initializes the lock and counter again, counts from 1 again.
    /// </summary>
    [TestMethod]
    public async Task WorkersClaimRowsUnderTheLockAndRescansRestart()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        PostgresTestClusterOptions options = new()
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, "shared_preload_libraries = 'Ankus.Examples.ParallelScanLwLock'"],
        };
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(options, token);
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        await ExecuteAsync(connection, """
            CREATE EXTENSION ankus_parallel_scan_lwlock;
            CREATE TABLE counted (value bigint, process integer);
            SET ankus_parallel_scan_lwlock.rows = 5000;
            SET parallel_setup_cost = 0;
            SET parallel_tuple_cost = 0;
            SET max_parallel_workers_per_gather = 2;
            SET parallel_leader_participation = off;
            """, token);

        Assert.AreEqual(
            "5000|5000|1|5000|t",
            await ScalarAsync<string>(connection, $"""
                SELECT concat_ws('|', count(*), count(DISTINCT value), min(value), max(value),
                    bool_and(process <> {connection.ProcessID}))
                FROM counted
                """, token));
        string plan = await PlanAsync(connection, "EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, SUMMARY OFF) SELECT * FROM counted", token);
        Assert.Contains("Workers Launched: 2", plan);

        // The inner Gather of a nested loop rescans for each outer row, and each rescan counts from 1 again.
        await ExecuteAsync(connection, "SET enable_hashjoin = off; SET enable_mergejoin = off; SET enable_material = off", token);
        Assert.AreEqual("3|15000|5000", await ScalarAsync<string>(connection, """
            SELECT concat_ws('|', count(DISTINCT o), count(*), count(DISTINCT c.value))
            FROM (VALUES (1), (2), (3)) AS outer_rows(o), counted AS c
            """, token));
    }

    /// <summary>
    /// Without shared preload, loading the extension fails with pgrx's message, since the lock's tranche can't be
    /// registered.
    /// </summary>
    [TestMethod]
    public Task SampleRequiresSharedPreload()
        => PostgresFixture.Cluster.RunInTransactionAsync(nameof(SampleRequiresSharedPreload),
            async (connection, transaction, token) =>
            {
                await ErrorTrap.InstallAsync(connection, transaction, token);
                // The extension's script has no functions, so loading the library is what runs its module initializer.
                Assert.AreEqual("XX000: this extension must be loaded via shared_preload_libraries.",
                    await ErrorTrap.RunAsync(connection, transaction, "LOAD 'Ankus.Examples.ParallelScanLwLock'", token));
            }, context.CancellationToken);

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(token));
    }

    // EXPLAIN returns each line of the plan as its own row.
    private static async Task<string> PlanAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        var plan = new System.Text.StringBuilder();
        while (await reader.ReadAsync(token))
        {
            plan.AppendLine(reader.GetString(0));
        }

        return plan.ToString();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
