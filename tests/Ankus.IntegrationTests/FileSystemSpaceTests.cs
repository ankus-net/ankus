using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Reads file system space through <c>PgFileSystem</c> in a backend and compares it with what df, or fsutil on
/// Windows, reports around the same moment, for a plain directory, a symbolic link to another file system, a Windows
/// junction and a folder where a volume is mounted. Other tests follow <c>pg_wal</c> where <c>initdb -X</c> puts it.
/// </summary>
/// <param name="context">The current cancellation and diagnostic context.</param>
[TestClass]
public sealed partial class FileSystemSpaceTests(TestContext context)
{
    /// <summary>
    /// The data directory, a file in it and a path relative to it report the file system that df or fsutil reports
    /// for the data directory.
    /// </summary>
    [TestMethod]
    public async Task ThePlainDirectoryMatchesTheSystemReport()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        string data = PostgresFixture.Cluster.DataDirectory;
        PgFileSystemSpace space = await ReadMatchingAsync(connection, data, data);
        Assert.IsGreaterThan(0L, space.TotalSize);
        Assert.IsLessThanOrEqualTo(space.TotalSize, space.TotalFreeSpace);
        Assert.IsLessThanOrEqualTo(space.TotalFreeSpace, space.AvailableFreeSpace);
        await ReadMatchingAsync(connection, Path.Join(data, "PG_VERSION"), data);
        await ReadMatchingAsync(connection, "global", data);
    }

    /// <summary>
    /// A symbolic link to a directory on another file system reports that file system, as a junction to another volume
    /// does on Windows. Linux links to <c>/dev/shm</c>, a tmpfs, and macOS to <c>/dev</c>, its devfs. A Windows
    /// symbolic link needs a privilege that a service account lacks, so it is checked only where it can be created.
    /// </summary>
    [TestMethod]
    public async Task ALinkToAnotherFileSystemReportsTheTarget()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        string data = PostgresFixture.Cluster.DataDirectory;
        await using Scratch scratch = Scratch.Create();
        string target = OperatingSystem.IsWindows() ? scratch.OnAnotherVolume(data) : OperatingSystem.IsMacOS() ? "/dev" : "/dev/shm";
        await AssertOtherFileSystemAsync(data, target);
        string link = Path.Join(scratch.Root, "link é");
        if (OperatingSystem.IsWindows())
        {
            await CreateJunctionAsync(scratch, link, target);
        }
        else
        {
            Directory.CreateSymbolicLink(link, target);
        }

        await AssertReportsTargetAsync(connection, link, target, data);
        await AssertReportsTargetAsync(connection, Path.Join(link, "."), target, data);
        if (OperatingSystem.IsWindows())
        {
            string symbolic = Path.Join(scratch.Root, "symbolic é");
            try
            {
                Directory.CreateSymbolicLink(symbolic, target);
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) == 1314)
            {
                context.WriteLine("This account may not create symbolic links, so only the junction was checked.");
                return;
            }

            scratch.Defer(() => Directory.Delete(symbolic));
            await AssertReportsTargetAsync(connection, symbolic, target, data);
        }
    }

    /// <summary>
    /// A folder where another volume is mounted reports that volume. Windows mounts the other volume at a folder on the
    /// data directory's volume by the volume's GUID path, which needs no administrator, and DriveInfo would report the
    /// folder's drive instead. macOS attaches a disk image at a folder. Linux reads <c>/dev/shm</c>, the folder where
    /// Linux mounts a tmpfs, since mounting one needs root.
    /// </summary>
    [TestMethod]
    public async Task AFolderMountReportsTheMountedVolume()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        string data = PostgresFixture.Cluster.DataDirectory;
        await using Scratch scratch = Scratch.Create();
        string mount = Path.Join(scratch.Root, "mount é");
        if (OperatingSystem.IsWindows())
        {
            string target = scratch.OnAnotherVolume(data);
            string root = Path.GetPathRoot(target)!;
            await MountVolumeAsync(scratch, mount, root);
            await AssertReportsTargetAsync(connection, mount, target, data);
            await AssertReportsTargetAsync(connection, Path.Join(mount, Path.GetRelativePath(root, target)), target, data);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            const long Size = 64L << 20;
            await AttachDiskImageAsync(scratch, mount, Size);
            await AssertOtherFileSystemAsync(data, mount);
            PgFileSystemSpace space = await AssertReportsTargetAsync(connection, mount, mount, data);
            Assert.AreEqual(Size, space.TotalSize);
            return;
        }

        await AssertOtherFileSystemAsync(data, "/dev/shm");
        await AssertReportsTargetAsync(connection, "/dev/shm", "/dev/shm", data);
    }

    /// <summary>
    /// A failure is the .NET exception .NET raises for the same error, naming the path and the system's error, which
    /// the function can catch. One left uncaught fails only its statement, and the same session carries on.
    /// </summary>
    [TestMethod]
    public async Task FailuresAreDotNetExceptions()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using Scratch scratch = Scratch.Create();
        string missing = Path.Join(scratch.Root, "missing é", "child");
        AssertFailure(await SpaceTextAsync(connection, missing), nameof(DirectoryNotFoundException), missing);
        if (!OperatingSystem.IsWindows())
        {
            await AssertUnixFailuresAsync(connection, scratch);
        }

        PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() =>
            ScalarAsync<long>(connection, "SELECT file_system.total_size(@path)", ("path", missing)));
        Assert.Contains($"Could not read the free space of the file system that holds '{missing}'", error.MessageText);
        Assert.AreEqual(42, await ScalarAsync<int>(connection, "SELECT 42"));
        Assert.IsGreaterThan(0L, await ScalarAsync<long>(connection, "SELECT file_system.total_size(@path)", ("path", PostgresFixture.Cluster.DataDirectory)));
    }

    /// <summary>
    /// The WAL directory of a cluster whose <c>pg_wal</c> is an ordinary directory is that directory.
    /// </summary>
    [TestMethod]
    public async Task TheWalDirectoryOfAnOrdinaryClusterIsItsPgWal()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        string expected = IntegrationEnvironment.PhysicalDirectory(new DirectoryInfo(Path.Join(PostgresFixture.Cluster.DataDirectory, "pg_wal")));
        Assert.AreEqual(expected, await ScalarAsync<string>(connection, "SELECT file_system.wal_directory()"), OperatingSystem.IsWindows());
    }

    /// <summary>
    /// Checks a symbolic link loop, which is an <see cref="IOException"/>, and a directory the server may not search.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private async Task AssertUnixFailuresAsync(NpgsqlConnection connection, Scratch scratch)
    {
        string loop = Path.Join(scratch.Root, "loop");
        File.CreateSymbolicLink(loop, Path.Join(scratch.Root, "loop back"));
        File.CreateSymbolicLink(Path.Join(scratch.Root, "loop back"), loop);
        AssertFailure(await SpaceTextAsync(connection, loop), nameof(IOException), loop);

        string locked = Path.Join(scratch.Root, "locked");
        Directory.CreateDirectory(locked);
        File.SetUnixFileMode(locked, UnixFileMode.None);
        scratch.Defer(() => File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
        string inside = Path.Join(locked, "inside");
        AssertFailure(await SpaceTextAsync(connection, inside), nameof(UnauthorizedAccessException), inside);
    }

    /// <summary>
    /// Checks that a failure's type, message and error code are those .NET gives the same system error.
    /// </summary>
    private static void AssertFailure(string result, string type, string path)
    {
        string[] fields = result.Split('|', 3);
        Assert.HasCount(3, fields, result);
        Assert.AreEqual(type, fields[0], result);
        int code = int.Parse(fields[1], CultureInfo.InvariantCulture);
        int error = OperatingSystem.IsWindows() ? code & 0xFFFF : code;
        Assert.IsGreaterThan(0, error, result);
        if (OperatingSystem.IsWindows())
        {
            Assert.AreEqual(unchecked((int)0x80070000) | error, code, result);
        }

        Assert.AreEqual($"Could not read the free space of the file system that holds '{path}': {Marshal.GetPInvokeErrorMessage(error)}", fields[2]);
    }

    private Task<string> SpaceTextAsync(NpgsqlConnection connection, string path)
        => ScalarAsync<string>(connection, "SELECT file_system.space(@path)", ("path", path));

    private async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(context.CancellationToken));
    }

    private async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(context.CancellationToken);
    }
}
