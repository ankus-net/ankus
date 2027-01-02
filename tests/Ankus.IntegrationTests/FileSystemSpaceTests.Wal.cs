using System.Security.Principal;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

public sealed partial class FileSystemSpaceTests
{
    /// <summary>
    /// A cluster whose <c>pg_wal</c> is a symbolic link, or on Windows a junction, to a directory on another file
    /// system, as <c>initdb -X</c> makes it, reports that directory as its WAL directory and that file system's space,
    /// and PostgreSQL writes its WAL there. Linux moves WAL to <c>/dev/shm</c>, macOS to a disk image mounted at a
    /// folder, and Windows to the temporary directory when that is on another volume than the data directory.
    /// </summary>
    [TestMethod]
    public async Task PgWalLinkedToAnotherFileSystemIsFollowed()
    {
        CancellationToken token = context.CancellationToken;
        await using Scratch scratch = Scratch.Create();
        PostgresTestClusterOptions options = await IntegrationEnvironment.CreateOptionsAsync(token);
        string location;
        if (OperatingSystem.IsWindows())
        {
            location = scratch.OnAnotherVolume(options.DataDirectoryBase);
        }
        else if (OperatingSystem.IsMacOS())
        {
            location = Path.Join(scratch.Root, "volume é");
            // Room for the segments that a checkpoint keeps and preallocates.
            await AttachDiskImageAsync(scratch, location, 256L << 20);
        }
        else
        {
            location = Path.Join("/dev/shm", "ankus-wal-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(location);
            scratch.Defer(() => Directory.Delete(location, recursive: true));
        }

        await AssertWalFollowedAsync(options, location, location);
    }

    /// <summary>
    /// A cluster whose <c>pg_wal</c> is a junction to a directory beneath a folder where another volume is mounted
    /// reports that volume's directory and space. DriveInfo would report the drive that holds the folder.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task PgWalUnderAFolderMountIsFollowed()
    {
        CancellationToken token = context.CancellationToken;
        await using Scratch scratch = Scratch.Create();
        PostgresTestClusterOptions options = await IntegrationEnvironment.CreateOptionsAsync(token);
        string location = scratch.OnAnotherVolume(options.DataDirectoryBase);
        string root = Path.GetPathRoot(location)!;
        string mount = Path.Join(scratch.Root, "volume é");
        await MountVolumeAsync(scratch, mount, root);
        await AssertWalFollowedAsync(options, Path.Join(mount, Path.GetRelativePath(root, location)), location);
    }

    /// <summary>
    /// A virtual disk mounted only at a folder, with no drive letter, reports its own space, and a cluster whose
    /// <c>pg_wal</c> is a junction to a directory on it names its WAL directory by that folder, as
    /// <c>GetFinalPathNameByHandleW</c> does. Attaching a virtual disk needs an administrator, which the CI runners'
    /// service account is not, so the test runs only in an elevated process.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task AVolumeMountedOnlyAtAFolderIsFollowed()
    {
        if (!IsAdministrator())
        {
            Assert.Inconclusive("Attaching a virtual disk needs an administrator; the other Windows tests mount volumes without one.");
        }

        CancellationToken token = context.CancellationToken;
        await using Scratch scratch = Scratch.Create();
        string mount = Path.Join(scratch.Root, "disk");
        await AttachVirtualDiskAsync(scratch, mount);
        await using (NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token))
        {
            PgFileSystemSpace space = await AssertReportsTargetAsync(connection, mount, mount, PostgresFixture.Cluster.DataDirectory);
            Assert.IsLessThanOrEqualTo(64L << 20, space.TotalSize);
            Assert.IsGreaterThan(32L << 20, space.TotalSize);
        }

        PostgresTestClusterOptions options = await IntegrationEnvironment.CreateOptionsAsync(token);
        string wal = await AssertWalFollowedAsync(options, mount, mount);
        Assert.StartsWith(mount + @"\", wal, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks that the test runs as an elevated administrator. A service account such as NETWORK SERVICE has an elevated
    /// token without being one, and the disk service refuses it.
    /// </summary>
    private static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Creates a 64 MB virtual disk with one NTFS volume and mounts the volume at a folder with no drive letter, as Disk
    /// Management does, and removes the mount point and the disk on cleanup.
    /// </summary>
    private async Task AttachVirtualDiskAsync(Scratch scratch, string folder)
    {
        CancellationToken token = context.CancellationToken;
        string disk = folder + ".vhdx";
        string attach = folder + "-attach.txt";
        string detach = folder + "-detach.txt";
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(attach, $"""
            create vdisk file="{disk}" maximum=64 type=expandable
            select vdisk file="{disk}"
            attach vdisk
            create partition primary
            format fs=ntfs quick label=ankusfs
            assign mount="{folder}"
            """, token);
        await File.WriteAllTextAsync(detach, $"""
            select vdisk file="{disk}"
            detach vdisk
            """, token);
        scratch.Defer(() =>
        {
            if (File.Exists(disk))
            {
                ProcessRunner.RunCheckedAsync("diskpart", ["/s", detach], s_environment, CancellationToken.None).GetAwaiter().GetResult();
            }
        });
        scratch.Defer(() => ProcessRunner.RunAsync("mountvol", [folder, "/D"], s_environment, CancellationToken.None).GetAwaiter().GetResult());
        await ProcessRunner.RunCheckedAsync("diskpart", ["/s", attach], s_environment, token);
        string volume = await VolumeNameAsync(folder);
        Assert.AreNotEqual(await VolumeNameAsync(Path.GetPathRoot(folder)!), volume);
    }

    /// <summary>
    /// Starts a cluster whose WAL lives in a new directory reached through a path, as <c>initdb -X</c> would link it,
    /// and checks the WAL directory and its space that the backend reports.
    /// </summary>
    /// <param name="options">The cluster's settings.</param>
    /// <param name="through">The directory, as <c>pg_wal</c>'s link names it, in which to create the WAL directory.</param>
    /// <param name="location">The same directory as the operating system reaches it without the link.</param>
    /// <returns>The WAL directory that the backend reports.</returns>
    private async Task<string> AssertWalFollowedAsync(PostgresTestClusterOptions options, string through, string location)
    {
        CancellationToken token = context.CancellationToken;
        string name = "wal é " + Guid.NewGuid().ToString("N")[..8];
        string target = Path.Join(location, name);
        await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(options, (attempt, _) =>
        {
            // A retried start makes a new data directory, so its WAL starts over in a fresh directory.
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            MoveWal(attempt.DataDirectory, Path.Join(through, name), token);
        }, token);
        string data = cluster.DataDirectory;
        string link = Path.Join(data, "pg_wal");
        try
        {
            await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
            await ExecuteAsync(connection, "CREATE EXTENSION ankus_test");
            string wal = await ScalarAsync<string>(connection, "SELECT file_system.wal_directory()");
            if (OperatingSystem.IsWindows())
            {
                // The temporary directory of a service account has short names, which the final path expands, so the
                // resolved path is checked by the volume it starts on and the file it reaches.
                Assert.AreEqual(Path.GetPathRoot(location), Path.GetPathRoot(wal), ignoreCase: true, wal);
                Assert.EndsWith(@"\" + name, wal, wal);
                string marker = "marker-" + Guid.NewGuid().ToString("N");
                await File.WriteAllTextAsync(Path.Join(target, marker), "", token);
                Assert.IsTrue(File.Exists(Path.Join(wal, marker)), wal);
                File.Delete(Path.Join(target, marker));
            }
            else
            {
                // realpath returns names as the file system stores them, and HFS+ stores them decomposed, so the disk
                // image's "wal é" comes back as "e" and a combining accent. Both macOS file systems treat the two forms
                // as one name.
                string expected = IntegrationEnvironment.PhysicalDirectory(new DirectoryInfo(target));
                Assert.AreEqual(OperatingSystem.IsMacOS() ? expected.Normalize() : expected, OperatingSystem.IsMacOS() ? wal.Normalize() : wal);
            }

            await AssertReportsTargetAsync(connection, wal, target, data);
            await AssertReportsTargetAsync(connection, link, target, data);

            // PostgreSQL's next segment appears in the new directory.
            string segment = await ScalarAsync<string>(connection, "SELECT pg_walfile_name(pg_switch_wal())");
            await ExecuteAsync(connection, "CREATE TABLE wal_probe AS SELECT generate_series(1, 1000) AS value; CHECKPOINT");
            string next = await ScalarAsync<string>(connection, "SELECT pg_walfile_name(pg_current_wal_lsn())");
            Assert.AreNotEqual(segment, next);
            Assert.IsTrue(File.Exists(Path.Join(target, next)), $"{next} is not in {target}.");
            return wal;
        }
        finally
        {
            // The data directory's recursive delete would treat a junction as a mount point, so the server stops and the
            // link goes first.
            ProcessResult stop = await ProcessRunner.RunAsync(cluster.Installation.PgCtlPath, ["stop", "-D", data, "-m", "fast", "-w"], s_environment, token);
            context.WriteLine(stop.StandardOutput + stop.StandardError);
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }
        }
    }

    /// <summary>
    /// Moves a new cluster's <c>pg_wal</c> to another directory and links it there, as <c>initdb -X</c> creates it: a
    /// symbolic link on Unix and a junction on Windows.
    /// </summary>
    private static void MoveWal(string data, string target, CancellationToken token)
    {
        string wal = Path.Join(data, "pg_wal");
        CopyDirectory(wal, target);
        Directory.Delete(wal, recursive: true);
        if (OperatingSystem.IsWindows())
        {
            // initdb's junction stores the target once, as PowerShell's does. mklink /J stores it again as the name to
            // display, and PostgreSQL reads a junction into MAX_PATH wide characters, so the server would not start
            // with an mklink junction to a target longer than about 127 characters.
            string command = $"$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path '{Quote(wal)}' -Target '{Quote(target)}' | Out-Null";
            ProcessRunner.RunCheckedAsync("powershell", ["-NoProfile", "-NonInteractive", "-Command", command], s_environment, token).GetAwaiter().GetResult();
        }
        else
        {
            Directory.CreateSymbolicLink(wal, target);
        }

        static string Quote(string text) => text.Replace("'", "''", StringComparison.Ordinal);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Join(destination, Path.GetFileName(file)));
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Join(destination, Path.GetFileName(directory)));
        }
    }
}
