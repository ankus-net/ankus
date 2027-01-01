using System.Diagnostics;
using System.Globalization;
using Ankus.PgConfig;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Chooses clusters' and fixtures' PostgreSQL by major or <c>pg_config</c>, so one test run mixes installed majors.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterMajorTests(TestContext context)
{
    /// <summary>
    /// Clusters chosen by major and by <c>pg_config</c> run side by side, and each server reports its own version.
    /// </summary>
    [TestMethod]
    public async Task ClustersRunTheChosenMajors()
    {
        CancellationToken token = context.CancellationToken;
        PostgresInstallation current = await IntegrationEnvironment.GetInstallationAsync(token);
        PostgresInstallation other = await FindOtherMajorAsync(current.Version.Major, token);
        await using PostgresTestCluster byMajor = await PostgresTestCluster.StartAsync(Choose(current.Version.Major, null), token);
        await using PostgresTestCluster otherByMajor = await PostgresTestCluster.StartAsync(Choose(other.Version.Major, null), token);
        await using PostgresTestCluster otherByPath = await PostgresTestCluster.StartAsync(Choose(null, other.PgConfigPath), token);
        await using PostgresTestCluster both = await PostgresTestCluster.StartAsync(Choose(current.Version.Major, current.PgConfigPath), token);
        Assert.AreEqual(current.Version.Major, await ServerMajorAsync(byMajor, token));
        Assert.AreEqual(other.Version.Major, await ServerMajorAsync(otherByMajor, token));
        Assert.AreEqual(other.Version.Major, await ServerMajorAsync(otherByPath, token));
        Assert.AreEqual(current.Version.Major, await ServerMajorAsync(both, token));
        Assert.AreEqual(other.PgConfigPath, otherByPath.Installation.PgConfigPath);
        Assert.AreEqual(current.PgConfigPath, both.Installation.PgConfigPath);
        Assert.AreEqual(other.Version.Major, otherByMajor.Installation.Version.Major);
        Assert.StartsWith($"{other.Version.Major}-", Path.GetFileName(otherByMajor.DataDirectory));
    }

    /// <summary>
    /// A fixture chosen by major publishes the extension for that major and installs it in a cluster of that major.
    /// </summary>
    [TestMethod]
    public async Task FixturesPublishForTheChosenMajor()
    {
        CancellationToken token = context.CancellationToken;
        PostgresInstallation current = await IntegrationEnvironment.GetInstallationAsync(token);
        PostgresInstallation other = await FindOtherMajorAsync(current.Version.Major, token);
        // The copy sits at the sample's depth, where its relative SDK import still resolves.
        string project = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "major-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(project);
        foreach (string file in Directory.GetFiles(Path.Join(IntegrationEnvironment.RepositoryRoot, "samples", "Ankus.Examples.Hello")))
        {
            File.Copy(file, Path.Join(project, Path.GetFileName(file)));
        }

        try
        {
            await using PostgresExtensionTest fixture = await PostgresExtensionTest.StartAsync(new PostgresExtensionTestOptions
            {
                ProjectPath = Path.Join(project, "Ankus.Examples.Hello.csproj"),
                PostgresMajor = other.Version.Major,
                DataDirectoryBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata"),
                BuildProperties = new Dictionary<string, string>
                {
                    ["AnkusPostgresMajor"] = current.Version.Major.ToString(CultureInfo.InvariantCulture),
                    ["AnkusPgConfigPath"] = current.PgConfigPath,
                },
            }, token);
            Assert.AreEqual(other.Version.Major, fixture.Cluster.Installation.Version.Major);
            Assert.AreEqual(other.Version.Major, await ServerMajorAsync(fixture.Cluster, token));
            await using NpgsqlConnection connection = await fixture.Cluster.OpenConnectionAsync(token);
            await using var command = new NpgsqlCommand("SELECT public.greet('major')", connection);
            Assert.AreEqual("Hello, major!", await command.ExecuteScalarAsync(token));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    /// <summary>
    /// A choice outside PostgreSQL 13–19, one beside an explicit installation, a <c>pg_config</c> of another major or no
    /// choice at all is rejected before anything starts.
    /// </summary>
    [TestMethod]
    public async Task ChoicesAreValidated()
    {
        CancellationToken token = context.CancellationToken;
        PostgresInstallation current = await IntegrationEnvironment.GetInstallationAsync(token);
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        foreach (int major in new[] { 12, 20 })
        {
            ArgumentException range = await Assert.ThrowsExactlyAsync<ArgumentException>(() => PostgresTestCluster.StartAsync(Choose(major, null), token));
            Assert.StartsWith("PostgresMajor must select PostgreSQL 13–19.", range.Message);
        }

        ArgumentException blank = await Assert.ThrowsExactlyAsync<ArgumentException>(() => PostgresTestCluster.StartAsync(Choose(null, " "), token));
        Assert.StartsWith("PgConfigPath must name a pg_config executable.", blank.Message);
        int wrong = current.Version.Major == 13 ? 14 : 13;
        InvalidOperationException mismatch = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => PostgresTestCluster.StartAsync(Choose(wrong, current.PgConfigPath), token));
        Assert.AreEqual(
            $"PostgresMajor selected PostgreSQL {wrong}, but '{current.PgConfigPath}' reports PostgreSQL {current.Version.Major}.",
            mismatch.Message);
        ArgumentException twice = await Assert.ThrowsExactlyAsync<ArgumentException>(() => PostgresTestCluster.StartAsync(
            new PostgresTestClusterOptions { Installation = current, PostgresMajor = current.Version.Major }, token));
        Assert.StartsWith("Installation already selects the PostgreSQL; leave PostgresMajor and PgConfigPath unset.", twice.Message);
        ArgumentException none = await Assert.ThrowsExactlyAsync<ArgumentException>(() => PostgresTestCluster.StartAsync(
            new PostgresTestClusterOptions { DataDirectoryBase = defaults.DataDirectoryBase }, token));
        Assert.StartsWith("Select the cluster's PostgreSQL with Installation, PostgresMajor or PgConfigPath.", none.Message);
        ArgumentException fixtureTwice = await Assert.ThrowsExactlyAsync<ArgumentException>(() => PostgresExtensionTest.StartAsync(
            new PostgresExtensionTestOptions
            {
                ProjectPath = Path.Join(IntegrationEnvironment.RepositoryRoot, "samples", "Ankus.Examples.Hello", "Ankus.Examples.Hello.csproj"),
                Installation = current,
                PgConfigPath = current.PgConfigPath,
            }, token));
        Assert.StartsWith("Installation already selects the PostgreSQL; leave PostgresMajor and PgConfigPath unset.", fixtureTwice.Message);
    }

    /// <summary>
    /// Finds an installed major other than the run's, nearest first, or reports the test inconclusive.
    /// </summary>
    private static async Task<PostgresInstallation> FindOtherMajorAsync(int current, CancellationToken token)
    {
        int[] majors = [.. Enumerable.Range(13, 7).Where(major => major != current).OrderBy(major => Math.Abs(major - current)).ThenByDescending(static major => major)];
        foreach (int major in majors)
        {
            try
            {
                return await PostgresInstallation.DiscoverAsync(major, token);
            }
            catch (FileNotFoundException)
            {
                // This major is not installed.
            }
        }

        Assert.Inconclusive($"Only PostgreSQL {current} is installed.");
        throw new UnreachableException();
    }

    private static PostgresTestClusterOptions Choose(int? major, string? pgConfigPath) => new()
    {
        PostgresMajor = major,
        PgConfigPath = pgConfigPath,
        DataDirectoryBase = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-pgdata"),
        LogDirectory = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-logs"),
        StartupTimeout = IntegrationEnvironment.StartupTimeout,
    };

    private static async Task<int> ServerMajorAsync(PostgresTestCluster cluster, CancellationToken token)
    {
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand("SELECT current_setting('server_version_num')::integer / 10000", connection);
        return Assert.IsInstanceOfType<int>(await command.ExecuteScalarAsync(token));
    }
}
