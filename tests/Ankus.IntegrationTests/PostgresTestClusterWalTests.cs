using System.Diagnostics;
using System.Globalization;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Keeps a cluster's write-ahead log on a small volume apart from its data directory, and fills that volume.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterWalTests(TestContext context)
{
    private const long VolumeSize = 64 * 1024 * 1024;

    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A volume holds about the size it was created with and refuses more once full. A created volume is gone once
    /// disposed, and a leased one is empty again. A volume set up ahead of time keeps its own size.
    /// </summary>
    [TestMethod]
    public async Task VolumesFillAndEmpty()
    {
        CancellationToken token = context.CancellationToken;
        bool leased = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PostgresTestVolume.EnvironmentVariable));
        string path;
        await using (PostgresTestVolume volume = await CreateVolumeAsync(token))
        {
            path = volume.Path;
            Assert.IsEmpty(ListOwnEntries(path));
            if (!leased)
            {
                (long total, _) = await VolumeSpace.ReadAsync(path, token);
                Assert.IsLessThanOrEqualTo(VolumeSize, total);
                Assert.IsGreaterThan(VolumeSize / 2, total);
            }

            if (!OperatingSystem.IsWindows())
            {
                Assert.IsTrue(File.GetUnixFileMode(path).HasFlag(UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
            }

            Directory.CreateDirectory(Path.Join(path, "left", "behind"));
            long written = await FillAsync(Path.Join(path, "left", "behind", "filler"), token);
            Assert.IsLessThan(64 * 1024, (await VolumeSpace.ReadAsync(path, token)).Available, $"{written} bytes left the volume with space.");
        }

        if (leased)
        {
            Assert.IsEmpty(ListOwnEntries(path));
        }
        else
        {
            Assert.IsFalse(Directory.Exists(path));
        }
    }

    /// <summary>
    /// A lease takes the first volume that no other lease holds and empties it, keeping the entries its file system
    /// keeps. A lease waits while every volume is held, until one is given back or the wait is canceled, and giving a
    /// volume back empties it.
    /// </summary>
    [TestMethod]
    public async Task LeasesHoldOneVolumeEach()
    {
        CancellationToken token = context.CancellationToken;
        DirectoryInfo root = Directory.CreateTempSubdirectory("ankus-volumes-");
        try
        {
            string first = root.CreateSubdirectory("v1").FullName;
            string second = root.CreateSubdirectory("v2").FullName;
            Directory.CreateDirectory(Path.Join(first, "lost+found"));
            Directory.CreateDirectory(Path.Join(first, "left", "behind"));
            await File.WriteAllTextAsync(Path.Join(first, "left", "behind", "file"), "left", token);
            await File.WriteAllTextAsync(Path.Join(first, "file"), "left", token);
            PostgresTestVolume firstLease = await PostgresTestVolume.LeaseAsync(root.FullName, token);
            await using (firstLease)
            {
                Assert.AreEqual(first, firstLease.Path);
                Assert.AreSequenceEqual([Path.Join(first, "lost+found")], Directory.GetFileSystemEntries(first));
                await using PostgresTestVolume secondLease = await PostgresTestVolume.LeaseAsync(root.FullName, token);
                Assert.AreEqual(second, secondLease.Path);
                using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task<PostgresTestVolume> waiting = PostgresTestVolume.LeaseAsync(root.FullName, canceling.Token);
                Assert.AreNotSame(waiting, await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(1), token)));
                await canceling.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
                waiting = PostgresTestVolume.LeaseAsync(root.FullName, token);
                await File.WriteAllTextAsync(Path.Join(first, "written"), "during the lease", token);
                Assert.AreNotSame(waiting, await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(1), token)));
                await firstLease.DisposeAsync();
                Assert.IsFalse(File.Exists(Path.Join(first, "written")));
                await using PostgresTestVolume thirdLease = await waiting.WaitAsync(s_limit, token);
                Assert.AreEqual(first, thirdLease.Path);
            }

            Assert.IsTrue(File.Exists(first + ".lock"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A cluster with <see cref="PostgresTestClusterOptions.WalDirectoryBase"/> keeps its log on the volume, where
    /// <c>pg_wal</c> links, and keeps its rows across a restart. Disposal removes the log's directory, with the
    /// junction that links it on Windows, and the data directory.
    /// </summary>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    [TestMethod]
    [DataRow(false, DisplayName = "this account")]
    [DataRow(true, DisplayName = "another account")]
    public async Task ClustersKeepTheirLogOnTheVolume(bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestVolume volume = await CreateVolumeAsync(token);
        string dataBase = account is null ? defaults.DataDirectoryBase : await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        try
        {
            PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(CreateOptions(defaults, dataBase, volume, account), token);
            await using (cluster)
            {
                Assert.IsNotNull(cluster.WalDirectory);
                Assert.AreEqual(volume.Path, Path.GetDirectoryName(cluster.WalDirectory));
                Assert.AreEqual(Path.GetFileName(cluster.DataDirectory), Path.GetFileName(cluster.WalDirectory));
                Assert.AreEqual(cluster.WalDirectory, await ReadWalLinkAsync(cluster, account, token), StringComparer.OrdinalIgnoreCase);
                (_, long free) = await VolumeSpace.ReadAsync(volume.Path, token);
                await ExecuteAsync(cluster, "CREATE TABLE kept (value integer); INSERT INTO kept VALUES (1); SELECT pg_switch_wal(); " +
                    "INSERT INTO kept VALUES (2)", token);
                Assert.IsLessThan(free, (await VolumeSpace.ReadAsync(volume.Path, token)).Available, "The new segment went elsewhere.");
                await cluster.StopAsync(cancellationToken: token);
                await cluster.StartAsync(token);
                Assert.AreEqual(2L, await CountAsync(cluster, token));
            }

            Assert.IsFalse(Directory.Exists(cluster.WalDirectory));
            Assert.IsFalse(Directory.Exists(cluster.DataDirectory));
        }
        finally
        {
            if (account is not null)
            {
                await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
            }
        }
    }

    /// <summary>
    /// Once the volume that holds the log is full, the server fails the next write that needs a new segment with a
    /// <c>PANIC</c>, cannot finish crash recovery, and exits. A restart fails while the volume stays full, and once
    /// space returns, a restart recovers the committed rows and takes new ones. Disposal then removes everything.
    /// </summary>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    [TestMethod]
    [DataRow(false, DisplayName = "this account")]
    [DataRow(true, DisplayName = "another account")]
    public async Task FullLogVolumesStopTheServerUntilSpaceReturns(bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestVolume volume = await CreateVolumeAsync(token);
        string dataBase = account is null ? defaults.DataDirectoryBase : await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        try
        {
            PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(CreateOptions(defaults, dataBase, volume, account), token);
            await using (cluster)
            {
                await ExecuteAsync(cluster, "CREATE TABLE kept (value integer); INSERT INTO kept VALUES (1)", token);
                using Process postmaster = FindPostmaster(cluster);
                string filler = Path.Join(volume.Path, "filler");
                await FillAsync(filler, token);
                // The switch leaves the current segment, and the next commit needs a new one that does not fit.
                await Assert.ThrowsAsync<NpgsqlException>(() => ExecuteAsync(cluster, "SELECT pg_switch_wal(); INSERT INTO kept VALUES (2)", token));
                await postmaster.WaitForExitAsync(token).WaitAsync(s_limit, token);
                string log = cluster.ReadServerLog();
                Assert.Contains("PANIC:", log);
                // PostgreSQL 18 and later say "shutting down due to", and earlier releases "aborting startup due to".
                Assert.Contains("due to startup process failure", log);
                InvalidOperationException failed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cluster.StartAsync(token));
                Assert.StartsWith("PostgreSQL startup failed", failed.Message);
                File.Delete(filler);
                await cluster.StartAsync(token);
                Assert.AreEqual(1L, await CountAsync(cluster, token));
                await ExecuteAsync(cluster, "INSERT INTO kept VALUES (3); SELECT pg_switch_wal(); INSERT INTO kept VALUES (4)", token);
                Assert.AreEqual(3L, await CountAsync(cluster, token));
            }

            Assert.IsFalse(Directory.Exists(cluster.WalDirectory));
            Assert.IsFalse(Directory.Exists(cluster.DataDirectory));
        }
        finally
        {
            if (account is not null)
            {
                await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
            }
        }
    }

    private static PostgresTestClusterOptions CreateOptions(PostgresTestClusterOptions defaults, string dataBase, PostgresTestVolume volume,
        string? account) => new()
        {
            Installation = defaults.Installation,
            DataDirectoryBase = dataBase,
            WalDirectoryBase = volume.Path,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            RunAs = account,
        };

    /// <summary>
    /// Lists a volume's entries other than those its file system keeps.
    /// </summary>
    private static string[] ListOwnEntries(string volume) =>
        [.. Directory.GetFileSystemEntries(volume).Where(static entry => Path.GetFileName(entry) is not ("lost+found" or "System Volume Information" or
            "$RECYCLE.BIN"))];

    /// <summary>
    /// Writes random bytes to a new file until the volume is full, in smaller pieces toward the end.
    /// </summary>
    /// <returns>The bytes written.</returns>
    private static async Task<long> FillAsync(string path, CancellationToken token)
    {
        byte[] bytes = new byte[1024 * 1024];
        Random.Shared.NextBytes(bytes);
        long written = 0;
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
        for (int piece = bytes.Length; piece >= 512; piece /= 2)
        {
            while (true)
            {
                try
                {
                    await stream.WriteAsync(bytes.AsMemory(0, piece), token);
                    written += piece;
                }
                catch (IOException)
                {
                    // A write that the disk cannot hold may leave part of itself, so the file's end is read back.
                    written = stream.Seek(0, SeekOrigin.End);
                    break;
                }
            }
        }

        return written;
    }

    /// <summary>
    /// Reads where the data directory's <c>pg_wal</c> links, as the server's account when another account runs it.
    /// </summary>
    private static async Task<string?> ReadWalLinkAsync(PostgresTestCluster cluster, string? account, CancellationToken token)
    {
        string link = Path.Join(cluster.DataDirectory, "pg_wal");
        if (account is null)
        {
            string? target = new DirectoryInfo(link).LinkTarget;
            // A junction's target can carry the prefix that names a path in Windows's object namespace.
            return target is null ? null : Path.GetFullPath(target.StartsWith(@"\??\", StringComparison.Ordinal) ? target[4..] : target);
        }

        string[] arguments = ["-n", "-u", account, "--", "readlink", "--", link];
        ProcessResult read = await ProcessRunner.RunAsync("sudo", arguments, new Dictionary<string, string?>(), token, workingDirectory: "/");
        read.EnsureSuccess("sudo", arguments);
        return read.StandardOutput.TrimEnd('\n');
    }

    /// <summary>
    /// Opens the postmaster that the cluster's log last records starting.
    /// </summary>
    private static Process FindPostmaster(PostgresTestCluster cluster)
    {
        string log = cluster.ReadServerLog();
        int start = log.LastIndexOf("starting PostgreSQL", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, "The server never logged its start.");
        // log_line_prefix is '[%m] [%p] [%c] [%a]: ', so the second field is the postmaster's process ID.
        int line = log.LastIndexOf('\n', start) + 1;
        int open = log.IndexOf("] [", line, StringComparison.Ordinal) + 3;
        int close = log.IndexOf(']', open);
        Process postmaster = Process.GetProcessById(int.Parse(log.AsSpan(open, close - open), CultureInfo.InvariantCulture));
        _ = postmaster.SafeHandle;
        return postmaster;
    }

    private static async Task ExecuteAsync(PostgresTestCluster cluster, string sql, CancellationToken token)
    {
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<long> CountAsync(PostgresTestCluster cluster, CancellationToken token)
    {
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM kept", connection);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>
    /// Creates or leases a small volume, and reports the case inconclusive where this host can do neither.
    /// </summary>
    /// <remarks>
    /// Without <see cref="PostgresTestVolume.EnvironmentVariable"/>, Linux mounts a volume through <c>sudo -n</c> and
    /// Windows attaches one from an elevated process, so an unprivileged container or an ordinary Windows session has no
    /// volume to give. macOS attaches a disk image without an administrator, so a failure there fails the case.
    /// </remarks>
    /// <param name="token">Cancels creation.</param>
    /// <returns>The volume, which the caller disposes.</returns>
    private static async Task<PostgresTestVolume> CreateVolumeAsync(CancellationToken token)
    {
        try
        {
            return await PostgresTestVolume.CreateAsync(VolumeSize, token);
        }
        catch (InvalidOperationException error) when (!OperatingSystem.IsMacOS() &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PostgresTestVolume.EnvironmentVariable)))
        {
            Assert.Inconclusive($"This host cannot create a test volume: {error.Message}");
            throw;
        }
    }
}
