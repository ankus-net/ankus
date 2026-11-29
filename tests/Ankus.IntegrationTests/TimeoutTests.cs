using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies the backend timeout API that PostgreSQL 15 through 19 bindings include through pgrx 0.20's header manifests.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class TimeoutTests(TestContext context)
{
    /// <summary>
    /// <c>get_timeout_active</c> reports PostgreSQL's statement timeout armed while a statement runs under a nonzero
    /// <c>statement_timeout</c> and not under zero, as pgrx's timeout.h binding test does.
    /// </summary>
    [TestMethod]
    public async Task StatementTimeoutIsActiveOnlyWhenSet()
    {
        if (PostgresFixture.Cluster.Installation.Version.Major < 15)
        {
            return;
        }

        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand("SET statement_timeout = '10s'", connection);
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = "SELECT datatype.statement_timeout_active()";
        Assert.IsTrue((bool)(await command.ExecuteScalarAsync(token))!);
        command.CommandText = "SET statement_timeout = 0";
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = "SELECT datatype.statement_timeout_active()";
        Assert.IsFalse((bool)(await command.ExecuteScalarAsync(token))!);
    }
}
