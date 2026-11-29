using Ankus.PgConfig;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Runs the ported pgrx <c>migration_fragments</c> example: a test fixture installs the extension at a temporary version
/// whose upgrade script assembles the unreleased fragments, and a database created from the previous release reaches it
/// with <c>ALTER EXTENSION ... UPDATE</c>.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class MigrationFragmentsExampleTests(TestContext context)
{
    private const string Members = """
        SELECT coalesce(string_agg(pg_describe_object(classid, objid, objsubid), ',' ORDER BY 1), '')
          FROM pg_depend
         WHERE refclassid = 'pg_extension'::regclass
           AND refobjid = (SELECT oid FROM pg_extension WHERE extname = 'ankus_migration_fragments')
           AND deptype = 'e'
        """;

    /// <summary>
    /// The extension under test is one patch past the project's version, the update path from 1.0.0 reaches it, and an
    /// upgraded database ends with the objects a new one has, which it can only do if the fragments ran in dependency
    /// order.
    /// </summary>
    [TestMethod]
    public async Task UnreleasedFragmentsUpgradeAnExistingDatabase()
    {
        CancellationToken token = context.CancellationToken;
        PostgresInstallation installation = await IntegrationEnvironment.GetInstallationAsync(token);
        string root = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "fragments-" + Guid.NewGuid().ToString("N")[..8]);
        await using PostgresTestInstallation staged = await PostgresTestInstallation.StageAsync(installation, root, token);
        await using PostgresExtensionTest fixture = await PostgresExtensionTest.StartAsync(new PostgresExtensionTestOptions
        {
            ProjectPath = Path.Join(IntegrationEnvironment.RepositoryRoot, "samples", "Ankus.Examples.MigrationFragments",
                "Ankus.Examples.MigrationFragments.csproj"),
            Installation = staged.Installation,
            DataDirectoryBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata"),
        }, token);
        await using NpgsqlConnection connection = await fixture.Cluster.OpenConnectionAsync(token);
        Assert.AreEqual("1.1.1", await ScalarAsync<string>(connection,
            "SELECT extversion FROM pg_extension WHERE extname = 'ankus_migration_fragments'", token));
        Assert.AreEqual("1.0.0--1.1.0--1.1.1", await ScalarAsync<string>(connection,
            "SELECT path FROM pg_extension_update_paths('ankus_migration_fragments') WHERE source = '1.0.0' AND target = '1.1.1'", token));

        // A new database goes straight to the temporary version, through the copy of the base schema made for it.
        await ExecuteAsync(connection, "DROP EXTENSION ankus_migration_fragments; CREATE EXTENSION ankus_migration_fragments", token);
        string fresh = await ScalarAsync<string>(connection, Members, token);

        // The generated 1.1.0 schema already has what the fragments add; taking it out again leaves the real 1.1.0 release.
        await ExecuteAsync(connection, """
            DROP EXTENSION ankus_migration_fragments;
            CREATE EXTENSION ankus_migration_fragments VERSION '1.1.0';
            ALTER EXTENSION ankus_migration_fragments DROP FUNCTION shout(text);
            DROP FUNCTION shout(text);
            ALTER EXTENSION ankus_migration_fragments DROP TABLE greeting_log;
            DROP TABLE greeting_log;
            ALTER EXTENSION ankus_migration_fragments UPDATE;
            """, token);
        Assert.AreEqual("1.1.1|HELLO|greeting_log_shouted", await ScalarAsync<string>(connection, """
            SELECT concat_ws('|', extversion, shout('hello'), (SELECT string_agg(indexname, ',') FROM pg_indexes WHERE tablename = 'greeting_log'))
              FROM pg_extension WHERE extname = 'ankus_migration_fragments'
            """, token));
        Assert.AreEqual(fresh, await ScalarAsync<string>(connection, Members, token));
        Assert.Contains("function shout(text)", fresh);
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
