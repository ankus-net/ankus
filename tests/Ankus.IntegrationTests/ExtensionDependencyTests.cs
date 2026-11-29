using Ankus.PgConfig;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies the test fixture installs an extension's required extensions, as pgrx's framework does.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class ExtensionDependencyTests(TestContext context)
{
    /// <summary>
    /// An extension whose control file requires another extension starts in the fixture, which creates it with
    /// <c>CASCADE</c> as pgrx's <c>CREATE EXTENSION ... CASCADE</c> does.
    /// </summary>
    [TestMethod]
    public async Task FixtureInstallsRequiredExtensionsWithCascade()
    {
        CancellationToken token = context.CancellationToken;
        PostgresInstallation installation = await IntegrationEnvironment.GetInstallationAsync(token);
        string root = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "cascade-" + Guid.NewGuid().ToString("N")[..8]);
        await using PostgresTestInstallation staged = await PostgresTestInstallation.StageAsync(installation, root, token);
        string extensions = Path.Join(staged.Installation.SharedDirectory, "extension");
        await File.WriteAllTextAsync(Path.Join(extensions, "ankus_cascade_dependency.control"),
            "default_version = '1.0'\nrelocatable = true\n", token);
        await File.WriteAllTextAsync(Path.Join(extensions, "ankus_cascade_dependency--1.0.sql"),
            "CREATE FUNCTION ankus_cascade_dependency() RETURNS integer LANGUAGE sql AS 'SELECT 41';\n" +
            "CREATE FUNCTION tests.dependency_probe() RETURNS integer LANGUAGE sql AS 'SELECT 6';\n", token);
        await using PostgresExtensionTest fixture = await PostgresExtensionTest.StartAsync(new PostgresExtensionTestOptions
        {
            ProjectPath = Path.Join(IntegrationEnvironment.RepositoryRoot, "tests", "Ankus.CascadeExtension", "Ankus.CascadeExtension.csproj"),
            Installation = staged.Installation,
            DataDirectoryBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata"),
            IncludeTests = true,
        }, token);
        await using NpgsqlConnection connection = await fixture.Cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT string_agg(extname, ',' ORDER BY extname) FILTER (WHERE extname LIKE 'ankus_cascade%'),
                   cascade_value()
              FROM pg_extension
            """, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        Assert.IsTrue(await reader.ReadAsync(token));
        Assert.AreEqual("ankus_cascade,ankus_cascade_dependency", reader.GetString(0));
        Assert.AreEqual(42, reader.GetInt32(1));
        await reader.CloseAsync();

        // Both extensions install test objects into the shared tests schema, which belongs to neither, as pgrx's
        // harness creates it outside extension membership before CREATE EXTENSION ... CASCADE.
        command.CommandText = """
            SELECT (SELECT count(*) FROM pg_depend WHERE classid = 'pg_namespace'::regclass
                      AND objid = 'tests'::regnamespace AND deptype = 'e'),
                   (SELECT string_agg(p.proname || ':' || e.extname, ',' ORDER BY p.proname)
                      FROM pg_proc p
                      JOIN pg_depend d ON d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e'
                      JOIN pg_extension e ON e.oid = d.refobjid
                     WHERE p.pronamespace = 'tests'::regnamespace),
                   tests.cascade_probe() + tests.dependency_probe()
            """;
        await using NpgsqlDataReader shared = await command.ExecuteReaderAsync(token);
        Assert.IsTrue(await shared.ReadAsync(token));
        Assert.AreEqual(0L, shared.GetInt64(0));
        Assert.AreEqual("cascade_probe:ankus_cascade,dependency_probe:ankus_cascade_dependency", shared.GetString(1));
        Assert.AreEqual(13, shared.GetInt32(2));
    }
}
