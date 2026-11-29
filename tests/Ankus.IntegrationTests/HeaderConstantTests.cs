using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies the macro constants generated from the selected PostgreSQL headers.
/// </summary>
/// <param name="context">The per-test cancellation context.</param>
[TestClass]
public sealed class HeaderConstantTests(TestContext context)
{
    /// <summary>
    /// The generated constants equal what the server built from the same headers reports: its block size, identifier
    /// limit and version, as pgrx's <c>pg_sys</c> constants do.
    /// </summary>
    [TestMethod]
    public async Task GeneratedConstantsMatchTheServer()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT datatype.header_constants(),
                   concat_ws('|', current_setting('block_size'), current_setting('max_identifier_length')::int + 1,
                       current_setting('server_version_num'), current_setting('server_version_num')::int / 10000)
            """, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(context.CancellationToken);
        Assert.IsTrue(await reader.ReadAsync(context.CancellationToken));
        Assert.AreEqual(reader.GetString(1), reader.GetString(0));
    }

    /// <summary>
    /// A real buffer locks and unlocks through <c>LockBuffer</c> with the generated modes on every major, which on
    /// PostgreSQL 19 are <c>BufferLockMode</c> members renumbered from the earlier macros, and the B-tree lock constants
    /// name the same modes, as pgrx 0.20.1 checks.
    /// </summary>
    [TestMethod]
    public async Task LockBufferTakesTheGeneratedModesOnEveryMajor()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT datatype.lock_and_unlock_buffer()", connection);
        string expected = PostgresFixture.Cluster.Installation.Version.Major >= 19 ? "True|True" : "n/a|True";
        Assert.AreEqual(expected, await command.ExecuteScalarAsync(context.CancellationToken));
    }
}
