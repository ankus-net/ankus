using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Runs the queries that backup, standby and upgrade tests share.
/// </summary>
internal static class RecoverySql
{
    /// <summary>
    /// Lists the ids in the tests' <c>kept</c> table, comma-separated in order, or an empty string.
    /// </summary>
    internal const string Rows = "SELECT coalesce(string_agg(id::text, ',' ORDER BY id), '') FROM kept";

    /// <summary>
    /// Reads the primary's current timeline from the name of the WAL segment it writes, which changes as soon as a
    /// promotion ends, before any checkpoint records it.
    /// </summary>
    internal const string Timeline = "SELECT substr(pg_walfile_name(pg_current_wal_lsn()), 1, 8)";

    /// <summary>
    /// Runs a query that returns one value of the expected type.
    /// </summary>
    internal static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(token));
    }

    /// <summary>
    /// Runs statements without results.
    /// </summary>
    internal static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// Polls a boolean query until it returns true, for up to two minutes.
    /// </summary>
    internal static async Task WaitForAsync(NpgsqlConnection connection, string condition, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        while (!await ScalarAsync<bool>(connection, condition, limit.Token))
        {
            await Task.Delay(100, limit.Token);
        }
    }

    /// <summary>
    /// Finishes the current WAL segment and waits until the archiver has copied it.
    /// </summary>
    internal static async Task SwitchAndArchiveAsync(NpgsqlConnection connection, CancellationToken token)
    {
        string segment = await ScalarAsync<string>(connection, "SELECT pg_walfile_name(pg_current_wal_lsn())", token);
        await ExecuteAsync(connection, "SELECT pg_switch_wal()", token);
        await WaitForAsync(connection, $"SELECT coalesce('{segment}' <= last_archived_wal, false) FROM pg_stat_archiver", token);
    }

    /// <summary>
    /// Logs in to a cluster as a role with a password over its usual address.
    /// </summary>
    internal static async Task<string> LogInAsync(Ankus.Testing.PostgresTestCluster cluster, string user, string? password, CancellationToken token)
    {
        NpgsqlConnectionStringBuilder builder = cluster.CreateConnectionStringBuilder();
        builder.Username = user;
        builder.Password = password;
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(token);
        return await ScalarAsync<string>(connection, "SELECT current_user", token);
    }
}
