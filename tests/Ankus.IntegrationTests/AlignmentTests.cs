using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies PgAlign against the alignment constants and macros of the PostgreSQL it runs in.
/// </summary>
/// <param name="context">The per-test cancellation context.</param>
[TestClass]
public sealed class AlignmentTests(TestContext context)
{
    /// <summary>
    /// PgAlign's constants and rounding equal the server's <c>ALIGNOF_*</c> values and <c>TYPEALIGN</c> family on this
    /// platform, as pgrx 0.20.1's <c>pg_sys::align</c> uses its build's constants.
    /// </summary>
    /// <param name="length">The length to round.</param>
    [TestMethod]
    [DataRow(0L)]
    [DataRow(1L)]
    [DataRow(7L)]
    [DataRow(8L)]
    [DataRow(33L)]
    [DataRow(8191L)]
    public async Task ManagedAlignmentMatchesTheServer(long length)
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT tests.alignment($1), datatype.managed_alignment($1)", connection);
        command.Parameters.AddWithValue(length);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(context.CancellationToken);
        Assert.IsTrue(await reader.ReadAsync(context.CancellationToken));
        Assert.AreEqual(reader.GetString(0), reader.GetString(1));
    }
}
