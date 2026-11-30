using System.Runtime.InteropServices;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Proves the cases pgrx 0.20's safety audit found unsafe in pgrx, which Ankus already reads correctly.
/// </summary>
/// <param name="context">The per-test cancellation context.</param>
[TestClass]
public sealed class SafetyAuditTests(TestContext context)
{
    /// <summary>
    /// A composite small enough to be stored with a one-byte header, three bytes shorter than the same value in memory,
    /// reads correctly from the table, as pgrx 0.20's <c>composite_row_type_make_tuple</c> test checks.
    /// </summary>
    [TestMethod]
    public Task StoredCompositesArriveWithAShortHeader()
        => PostgresFixture.Cluster.RunInTransactionAsync(nameof(StoredCompositesArriveWithAShortHeader),
            async (connection, transaction, token) =>
            {
                await using var command = new NpgsqlCommand("""
                    CREATE TYPE audit_dog AS (name text, scritches integer);
                    CREATE TEMP TABLE stored_dogs (dog audit_dog);
                    INSERT INTO stored_dogs VALUES (ROW('Nami', 7));
                    """, connection, transaction);
                await command.ExecuteNonQueryAsync(token);
                command.CommandText = """
                    SELECT pg_column_size(ROW('Nami', 7)::audit_dog) - pg_column_size(dog),
                           datatype.stored_composite_argument(dog)
                      FROM stored_dogs
                    """;
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
                Assert.IsTrue(await reader.ReadAsync(token));
                Assert.AreEqual(3, reader.GetInt32(0));
                Assert.AreEqual("Nami|7", reader.GetString(1));
            }, context.CancellationToken);

    /// <summary>
    /// Array elements have the same datum bits as the scalar values, as PostgreSQL's <c>fetch_att</c> widens them.
    /// </summary>
    [TestMethod]
    public async Task ArrayElementsWidenLikeScalarValues()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT datatype.array_elements_widen_like_values()", connection);
        // fetch_att reads a 1-, 2- or 4-byte value as a C integer of that width, so each widens as its C type does. Plain
        // char is unsigned on Linux ARM64, so "char" widens to 0xFF there, in the server's own Datum too.
        const string AllOnes = "ffffffffffffffff/ffffffffffffffff";
        string character = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "00000000000000ff/00000000000000ff" : AllOnes;
        Assert.AreEqual($"{AllOnes},{AllOnes},{character},{AllOnes},{AllOnes},ffffffffbfc00000/ffffffffbfc00000",
            await command.ExecuteScalarAsync(context.CancellationToken));
    }

    /// <summary>
    /// MERGE ... RETURNING returns its rows through SPI on PostgreSQL 17 and later; earlier majors reject its syntax.
    /// </summary>
    [TestMethod]
    public Task MergeReturningReturnsRowsThroughSpi()
        => PostgresFixture.Cluster.RunInTransactionAsync(nameof(MergeReturningReturnsRowsThroughSpi),
            async (connection, transaction, token) =>
            {
                await using var command = new NpgsqlCommand("SELECT datatype.merge_returning_through_spi()", connection, transaction);
                if (PostgresFixture.Cluster.Installation.Version.Major < 17)
                {
                    PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => command.ExecuteScalarAsync(token));
                    Assert.AreEqual(PostgresErrorCodes.SyntaxError, error.SqlState, error.MessageText);
                    return;
                }

                Assert.AreEqual("UPDATE:1:11,INSERT:2:20", await command.ExecuteScalarAsync(token));
            }, context.CancellationToken);
}
