using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

public sealed partial class FileSystemSpaceTests
{
    /// <summary>
    /// Gives BSD df's 512-byte blocks explicitly and keeps the tools' messages in English.
    /// </summary>
    private static readonly Dictionary<string, string?> s_environment = new(StringComparer.Ordinal)
    {
        ["BLOCKSIZE"] = "512",
        ["LC_ALL"] = "C",
    };

    /// <summary>
    /// Reads a path's space in the backend between two readings from the operating system's tool for another path on
    /// the same file system, until the backend's numbers lie between the two, allowing for writes in between.
    /// </summary>
    /// <param name="connection">The session that reads the space.</param>
    /// <param name="path">The path the backend reads.</param>
    /// <param name="reportPath">The path the operating system's tool reads.</param>
    /// <returns>The backend's matching numbers.</returns>
    private async Task<PgFileSystemSpace> ReadMatchingAsync(NpgsqlConnection connection, string path, string reportPath)
    {
        List<string> attempts = [];
        for (int attempt = 1; ; attempt++)
        {
            SystemReport before = await ReadSystemReportAsync(reportPath);
            string text = await SpaceTextAsync(connection, path);
            SystemReport after = await ReadSystemReportAsync(reportPath);
            string[] fields = text.Split('|');
            Assert.HasCount(3, fields, $"{path}: {text}");
            var space = new PgFileSystemSpace(long.Parse(fields[0], CultureInfo.InvariantCulture),
                long.Parse(fields[1], CultureInfo.InvariantCulture), long.Parse(fields[2], CultureInfo.InvariantCulture));

            // Other processes, such as other CI jobs on the same disk, create and delete files between the readings, so
            // free space can rise and fall within them. The backend's numbers may stray from the readings by 1/64 of
            // the file system, at most 1 GiB; a wrong block size strays much further, and AssertReportsTargetAsync
            // tells two disks apart. df counts 512-byte blocks on macOS and exact bytes elsewhere.
            long slack = (OperatingSystem.IsMacOS() ? 511 : 0) + Math.Min(1L << 30, Math.Max(before.Total, after.Total) / 64);
            if (IsBetween(space.TotalSize, before.Total, after.Total, slack) && IsBetween(space.TotalFreeSpace, before.Free, after.Free, slack) &&
                IsBetween(space.AvailableFreeSpace, before.Available, after.Available, slack))
            {
                context.WriteLine($"{path}: {space} between {before} and {after}");
                return space;
            }

            attempts.Add($"{space} between {before} and {after}");
            if (attempt == 5)
            {
                Assert.Fail($"The backend's space for {path} never matched the system's report for {reportPath}:\n{string.Join('\n', attempts)}");
            }
        }
    }

    private static bool IsBetween(long value, long first, long second, long slack)
        => value >= Math.Min(first, second) - slack && value <= Math.Max(first, second) + slack;

    /// <summary>
    /// Checks that a path reports the target's file system and not the data directory's.
    /// </summary>
    /// <returns>The backend's numbers for the path.</returns>
    private async Task<PgFileSystemSpace> AssertReportsTargetAsync(NpgsqlConnection connection, string path, string target, string data)
    {
        PgFileSystemSpace space = await ReadMatchingAsync(connection, path, target);
        SystemReport other = await ReadSystemReportAsync(data);
        Assert.IsFalse(space.TotalSize == other.Total && Math.Abs(space.TotalFreeSpace - other.Free) < 1L << 30,
            $"{path} reported {space}, which is the data directory's file system, {other}.");
        return space;
    }

    /// <summary>
    /// Checks that the operating system places two paths on different file systems.
    /// </summary>
    private async Task AssertOtherFileSystemAsync(string data, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.AreNotEqual(await VolumeNameAsync(Path.GetPathRoot(data)!), await VolumeNameAsync(Path.GetPathRoot(target)!));
            return;
        }

        Assert.AreNotEqual((await ReadSystemReportAsync(data)).Mount, (await ReadSystemReportAsync(target)).Mount);
    }

    /// <summary>
    /// Reads a file system's space with df, or fsutil on Windows, as the operating system's own tools report it.
    /// </summary>
    private async Task<SystemReport> ReadSystemReportAsync(string path)
    {
        CancellationToken token = context.CancellationToken;
        if (OperatingSystem.IsWindows())
        {
            // A service account may not open a volume by its drive letter, but fsutil accepts any directory on it.
            ProcessResult fsutil = await ProcessRunner.RunAsync("fsutil", ["volume", "diskfree", path], s_environment, token);
            fsutil.EnsureSuccess("fsutil", ["volume", "diskfree", path]);
            Dictionary<string, long> values = new(StringComparer.OrdinalIgnoreCase);
            foreach (string line in fsutil.StandardOutput.Split('\n'))
            {
                int colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    // Older releases write "Total # of free bytes" and "Total # of avail free bytes".
                    string label = line[..colon].Trim().Replace("# of ", "", StringComparison.Ordinal).Replace("avail free", "quota free", StringComparison.Ordinal);
                    string number = line[(colon + 1)..].Split('(')[0];
                    string digits = string.Concat(number.Where(char.IsAsciiDigit));
                    if (digits.Length > 0)
                    {
                        values[label] = long.Parse(digits, CultureInfo.InvariantCulture);
                    }
                }
            }

            return new SystemReport(values["Total bytes"], values["Total free bytes"], values["Total quota free bytes"], "");
        }

        string[] arguments = OperatingSystem.IsMacOS() ? ["-P", path] : ["-P", "-B1", path];
        ProcessResult df = await ProcessRunner.RunAsync("df", arguments, s_environment, token);
        df.EnsureSuccess("df", arguments);
        string last = df.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1];
        Match match = DfLine().Match(last);
        Assert.IsTrue(match.Success, df.StandardOutput);
        long unit = OperatingSystem.IsMacOS() ? 512 : 1;
        long total = long.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture) * unit;
        long used = long.Parse(match.Groups["used"].Value, CultureInfo.InvariantCulture) * unit;
        long available = long.Parse(match.Groups["available"].Value, CultureInfo.InvariantCulture) * unit;
        // macOS df counts only an APFS volume's own blocks as used, while the volumes of a container share its free
        // blocks, so the free count comes from DriveInfo, which reads statfs there.
        long free = OperatingSystem.IsMacOS() ? new DriveInfo(path).TotalFreeSpace : total - used;
        return new SystemReport(total, free, available, match.Groups["mount"].Value);
    }

    /// <summary>
    /// Matches df's portable line: the file system, total, used and available blocks, capacity and mount point.
    /// </summary>
    [GeneratedRegex(@"^\S.*?\s+(?<total>\d+)\s+(?<used>\d+)\s+(?<available>\d+)\s+(?:\d+%|-)\s+(?<mount>/.*?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DfLine();

    /// <summary>
    /// Creates a Windows junction with <c>mklink /J</c>, which needs no privilege, and removes it first on cleanup.
    /// </summary>
    private async Task CreateJunctionAsync(Scratch scratch, string link, string target)
    {
        await ProcessRunner.RunCheckedAsync("cmd", ["/c", "mklink", "/J", link, target], s_environment, context.CancellationToken);
        scratch.Defer(() => Directory.Delete(link));
    }

    /// <summary>
    /// Mounts the volume that holds a root at a folder by its GUID path. This writes the same mount point that Disk
    /// Management and <c>mountvol</c> write, without registering it with the mount manager, which needs an
    /// administrator.
    /// </summary>
    private async Task MountVolumeAsync(Scratch scratch, string folder, string root)
    {
        string volume = await VolumeNameAsync(root);
        await CreateJunctionAsync(scratch, folder, volume);
        Assert.AreEqual(volume, await VolumeNameAsync(folder), $"{folder} is not a mount point of {root}.");
    }

    /// <summary>
    /// Gets the GUID path of the volume mounted at a root or folder, as <c>mountvol</c> lists it.
    /// </summary>
    private async Task<string> VolumeNameAsync(string mountPoint)
    {
        ProcessResult result = await ProcessRunner.RunCheckedAsync("mountvol", [mountPoint, "/L"], s_environment, context.CancellationToken);
        string volume = result.StandardOutput.Trim();
        Assert.StartsWith(@"\\?\Volume{", volume, result.StandardOutput);
        return volume;
    }

    /// <summary>
    /// Creates a macOS disk image whose HFS+ volume spans the whole image and attaches it at a folder, and detaches and
    /// deletes it on cleanup.
    /// </summary>
    /// <param name="scratch">The test's scratch space.</param>
    /// <param name="folder">The folder to attach the image at.</param>
    /// <param name="size">The image's size in bytes, a whole number of mebibytes.</param>
    [SupportedOSPlatform("macos")]
    private async Task AttachDiskImageAsync(Scratch scratch, string folder, long size)
    {
        CancellationToken token = context.CancellationToken;
        Directory.CreateDirectory(folder);
        string image = folder + ".dmg";
        string megabytes = (size >> 20).ToString(CultureInfo.InvariantCulture) + "m";
        await ProcessRunner.RunCheckedAsync("hdiutil", ["create", "-size", megabytes, "-fs", "HFS+", "-volname", "ankus-fs", "-layout", "NONE", image],
            s_environment, token);
        scratch.Defer(() => File.Delete(image));
        await ProcessRunner.RunCheckedAsync("hdiutil", ["attach", image, "-mountpoint", folder, "-nobrowse", "-noverify", "-noautoopen"],
            s_environment, token);
        scratch.Defer(() => ProcessRunner.RunCheckedAsync("hdiutil", ["detach", folder], s_environment, CancellationToken.None).GetAwaiter().GetResult());
    }

    /// <summary>
    /// One reading of a file system's space from the operating system's own tool, with its mount point on Unix.
    /// </summary>
    /// <param name="Total">The total size in bytes.</param>
    /// <param name="Free">The free bytes.</param>
    /// <param name="Available">The bytes available to an unprivileged user, or the caller's quota on Windows.</param>
    /// <param name="Mount">The mount point that df names, or empty on Windows.</param>
    private sealed record SystemReport(long Total, long Free, long Available, string Mount);

    /// <summary>
    /// Owns a test's directories, links and mounts, and removes them in reverse order, links and mounts before the
    /// directories that hold them, so a recursive delete never reaches through one.
    /// </summary>
    /// <param name="root">The test's own directory on the data directory's volume.</param>
    private sealed class Scratch(string root) : IAsyncDisposable
    {
        private readonly List<Action> _cleanup = [];

        /// <summary>
        /// Gets the test's own directory.
        /// </summary>
        internal string Root { get; } = root;

        /// <summary>
        /// Creates a directory beside the test clusters' data directories, on the same volume.
        /// </summary>
        /// <returns>The scratch space.</returns>
        internal static Scratch Create()
        {
            string root = Path.Join(IntegrationEnvironment.RepositoryRoot, "artifacts", "test-file-system", Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(root);
            var scratch = new Scratch(root);
            scratch.Defer(() => Directory.Delete(root, recursive: true));
            return scratch;
        }

        /// <summary>
        /// Registers a cleanup step, which runs before the steps registered earlier.
        /// </summary>
        /// <param name="step">The step.</param>
        internal void Defer(Action step) => _cleanup.Add(step);

        /// <summary>
        /// Creates a directory on another volume than a path, in the first of the temporary directory, the local
        /// application data folder and the profile that lies on one. A CI runner's temporary directory is usually on
        /// the checkout's volume, and its account's profile on the system volume.
        /// </summary>
        /// <param name="path">The path whose volume to avoid.</param>
        /// <returns>The new directory.</returns>
        internal string OnAnotherVolume(string path)
        {
            string[] candidates =
            [
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ];
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            string? parent = candidates.FirstOrDefault(candidate => candidate.Length > 0 &&
                !string.Equals(Path.GetPathRoot(Path.GetFullPath(candidate)), root, StringComparison.OrdinalIgnoreCase));
            if (parent is null)
            {
                Assert.Inconclusive($"{string.Join(", ", candidates)} share a volume with {path}, so there is no other volume to use.");
            }

            string directory = Path.Join(parent, "ankus-fs-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(directory);
            Defer(() => Directory.Delete(directory, recursive: true));
            return directory;
        }

        /// <summary>
        /// Runs every cleanup step, newest first, and reports the failures together.
        /// </summary>
        /// <returns>A completed task.</returns>
        public ValueTask DisposeAsync()
        {
            List<Exception> failures = [];
            for (int index = _cleanup.Count - 1; index >= 0; index--)
            {
                try
                {
                    _cleanup[index]();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    failures.Add(exception);
                }
            }

            _cleanup.Clear();
            return failures.Count == 0 ? ValueTask.CompletedTask : ValueTask.FromException(new AggregateException(failures));
        }
    }
}
