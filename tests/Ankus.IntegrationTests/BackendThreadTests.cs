using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies which threads may reach PostgreSQL.
/// </summary>
/// <param name="context">The per-test cancellation context.</param>
[TestClass]
public sealed class BackendThreadTests(TestContext context)
{
    /// <summary>
    /// The backend thread passes <c>PgBackendThread.AssertActive</c> and <c>PgInterrupts.Check</c>, while a thread the call
    /// starts fails both before reading backend state, as pgrx's <c>assert_active_thread()</c> and
    /// <c>check_for_interrupts()</c> do, and the session stays usable.
    /// </summary>
    [TestMethod]
    public async Task OtherThreadsCannotReachTheBackend()
    {
        const string Rejected = "PostgreSQL APIs can only be used on the active PostgreSQL backend thread.";
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT datatype.off_thread_backend_access()", connection);
        Assert.AreEqual($"True|False|{Rejected}|{Rejected}", await command.ExecuteScalarAsync(context.CancellationToken));
        command.CommandText = "SELECT 42";
        Assert.AreEqual(42, await command.ExecuteScalarAsync(context.CancellationToken));
    }

    /// <summary>
    /// The generated extension version equals the version PostgreSQL recorded when it installed the extension, so code
    /// needn't query <c>pg_extension</c> for it.
    /// </summary>
    [TestMethod]
    public async Task GeneratedExtensionVersionMatchesTheInstalledOne()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT datatype.generated_extension_versions(), (SELECT extversion FROM pg_extension WHERE extname = 'ankus_test')", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(context.CancellationToken);
        Assert.IsTrue(await reader.ReadAsync(context.CancellationToken));
        string[] generated = reader.GetString(0).Split('|');
        Assert.AreEqual(reader.GetString(1), generated[0]);
        Assert.IsFalse(string.IsNullOrEmpty(generated[1]));
    }
}
