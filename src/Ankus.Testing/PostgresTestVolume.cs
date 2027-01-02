using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// A small file system for a test, such as one that holds a cluster's write-ahead log through
/// <see cref="PostgresTestClusterOptions.WalDirectoryBase"/>, so the test can fill the disk beneath the log.
/// </summary>
/// <remarks>
/// <para>
/// When <c>ANKUS_TEST_VOLUMES</c> names a directory of volumes set up ahead of time, each a subdirectory where a small
/// file system is mounted, the volume is a lease on the first one that no other process holds. A lock file beside it,
/// named for it with <c>.lock</c> appended, keeps it to one lease at a time across processes, and the lease empties
/// the volume when it begins and when it ends. Otherwise the volume is created: on macOS as a disk image that
/// <c>hdiutil</c> attaches with ownership honored, which needs no administrator; on Linux as a <c>tmpfs</c> mounted through <c>sudo -n</c>;
/// and on Windows as a virtual disk that <c>diskpart</c> attaches, which needs an elevated process. A created volume is
/// mounted beneath <c>/tmp</c> on Linux and macOS, which every account can search, and beneath the temporary directory
/// on Windows.
/// </para>
/// <para>
/// Every account can create entries in the volume's root, as in <c>/tmp</c>, so a server that
/// <see cref="PostgresTestClusterOptions.RunAs"/> runs as another account can keep its log there. Volumes set up ahead
/// of time need the same access, and the directory that holds them must let every account create the lock files.
/// Disposal detaches a created file system and removes its image, or empties a leased volume and ends the lease.
/// Creating and detaching a file system runs each command to its end, so cancellation takes effect between them and
/// leaves nothing attached.
/// </para>
/// </remarks>
public sealed class PostgresTestVolume : IAsyncDisposable
{
    /// <summary>
    /// The environment variable that names a directory of volumes set up ahead of time, each a subdirectory where a
    /// small file system is mounted.
    /// </summary>
    public const string EnvironmentVariable = "ANKUS_TEST_VOLUMES";

    private const long Mebibyte = 1024 * 1024;

    /// <summary>
    /// How long a command that creates or detaches a file system may take before it is ended.
    /// </summary>
    private static readonly TimeSpan s_commandLimit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The entries that a file system keeps in its root, which emptying a leased volume leaves: ext4's
    /// <c>lost+found</c>, and the system folders of an NTFS volume.
    /// </summary>
    private static readonly HashSet<string> s_keptEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "lost+found", "System Volume Information", "$RECYCLE.BIN",
    };

    private readonly Func<Task> _release;

    private int _disposed;

    private PostgresTestVolume(string path, Func<Task> release)
    {
        Path = path;
        _release = release;
    }

    /// <summary>
    /// Gets the root of the volume's file system, which is empty when the volume is created or leased apart from entries
    /// its file system keeps, such as ext4's <c>lost+found</c>.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Creates a small file system, or leases one of those in the directory that <c>ANKUS_TEST_VOLUMES</c> names.
    /// </summary>
    /// <param name="size">
    /// The file system's size in bytes, at least 16 MiB, rounded up to whole mebibytes. A volume set up ahead of time
    /// keeps its own size.
    /// </param>
    /// <param name="cancellationToken">Cancels creating the file system or waiting for a lease.</param>
    /// <returns>The volume, which the caller disposes.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is less than 16 MiB.</exception>
    /// <exception cref="InvalidOperationException">
    /// The file system could not be created, such as on Linux without <c>sudo -n</c> or on Windows without elevation,
    /// and <c>ANKUS_TEST_VOLUMES</c> is not set, or the directory it names holds no volumes.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static async Task<PostgresTestVolume> CreateAsync(long size, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 16 * Mebibyte);
        cancellationToken.ThrowIfCancellationRequested();
        string? shared = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrEmpty(shared))
        {
            return await LeaseAsync(System.IO.Path.GetFullPath(shared), cancellationToken).ConfigureAwait(false);
        }

        long mebibytes = (size + Mebibyte - 1) / Mebibyte;
        // A server that another account runs reaches its log through the mount point's parent. macOS gives each account a
        // private temporary directory, and every account can search /tmp.
        string parent = OperatingSystem.IsWindows() ? System.IO.Path.GetTempPath() : "/tmp";
        string mount = System.IO.Path.Join(parent, "ankus-volume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(mount);
        // A mount that fails removes its mount point itself.
        Func<Task> release = () =>
        {
            if (Directory.Exists(mount))
            {
                Directory.Delete(mount);
            }

            return Task.CompletedTask;
        };
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                release = await AttachImageAsync(mount, mebibytes).ConfigureAwait(false);
            }
            else if (OperatingSystem.IsWindows())
            {
                release = await AttachVirtualDiskAsync(mount, mebibytes).ConfigureAwait(false);
            }
            else
            {
                release = await MountTemporaryFileSystemAsync(mount, mebibytes).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ShareWithEveryAccount(mount);
            return new PostgresTestVolume(mount, release);
        }
        catch
        {
            await release().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Detaches a created file system and removes it, or empties a leased volume and ends the lease.
    /// </summary>
    /// <returns>A task completing after cleanup.</returns>
    /// <exception cref="InvalidOperationException">
    /// The file system could not be detached, such as while a file on it is open, or an entry in a leased volume could not
    /// be removed.
    /// </exception>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _release().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Leases the first volume in the directory that no other process holds, waiting while every one is held, and
    /// empties it.
    /// </summary>
    /// <param name="root">The directory that holds the volumes.</param>
    /// <param name="cancellationToken">Cancels waiting for a lease.</param>
    /// <returns>The leased volume, which the caller disposes.</returns>
    internal static async Task<PostgresTestVolume> LeaseAsync(string root, CancellationToken cancellationToken)
    {
        string[] volumes = Directory.Exists(root) ? Directory.GetDirectories(root) : [];
        if (volumes.Length == 0)
        {
            throw new InvalidOperationException($"{EnvironmentVariable} names {root}, which holds no volume directories.");
        }

        Array.Sort(volumes, StringComparer.Ordinal);
        while (true)
        {
            foreach (string volume in volumes)
            {
                // A lock beside each volume marks it as leased, across processes and repositories, and ends with the
                // process that holds it.
                if (TryLock(volume + ".lock") is FileStream held)
                {
                    try
                    {
                        await EmptyAsync(volume).ConfigureAwait(false);
                        return new PostgresTestVolume(volume, async () =>
                        {
                            try
                            {
                                await EmptyAsync(volume).ConfigureAwait(false);
                            }
                            finally
                            {
                                await held.DisposeAsync().ConfigureAwait(false);
                            }
                        });
                    }
                    catch
                    {
                        await held.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes every entry in a leased volume but those its file system keeps, removing another account's entries as
    /// that account through <c>sudo -n</c>, as for a server that <see cref="PostgresTestClusterOptions.RunAs"/> ran.
    /// </summary>
    /// <exception cref="InvalidOperationException">An entry could not be removed.</exception>
    private static async Task EmptyAsync(string volume)
    {
        foreach (string entry in Directory.GetFileSystemEntries(volume))
        {
            if (s_keptEntries.Contains(System.IO.Path.GetFileName(entry)))
            {
                continue;
            }

            try
            {
                if (!Directory.Exists(entry))
                {
                    File.Delete(entry);
                }
                else
                {
                    // A link to a directory goes alone, leaving its target.
                    Directory.Delete(entry, recursive: new DirectoryInfo(entry).LinkTarget is null);
                }
            }
            catch (Exception error) when (!OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException)
            {
                ProcessResult owner = await RunAsync("stat", [OperatingSystem.IsMacOS() ? "-f" : "-c", OperatingSystem.IsMacOS() ? "%Su" : "%U", "--", entry])
                    .ConfigureAwait(false);
                ProcessResult removed = owner.ExitCode == 0
                    ? await RunAsync("sudo", ["-n", "-u", owner.StandardOutput.Trim(), "--", "rm", "-rf", "--", entry]).ConfigureAwait(false)
                    : owner;
                if (removed.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"{entry} in the leased volume could not be removed, as this account or through sudo -n as its owner.\n{removed.StandardError}", error);
                }
            }
        }
    }

    /// <summary>
    /// Opens a lease's lock file for this process alone, creating it so that every account can open it, or returns null
    /// while another process holds it.
    /// </summary>
    private static FileStream? TryLock(string path)
    {
        try
        {
            // An existing file is opened without O_CREAT, which Linux refuses for another account's file in a shared
            // sticky directory.
            return File.Exists(path)
                ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                : CreateLock(path);
        }
        catch (IOException) when (File.Exists(path))
        {
            return null;
        }
        catch (UnauthorizedAccessException) when (File.Exists(path) && !OperatingSystem.IsWindows() &&
            !File.GetUnixFileMode(path).HasFlag(UnixFileMode.OtherWrite))
        {
            // Another account created the file and has not yet let every account open it.
            return null;
        }
    }

    private static FileStream CreateLock(string path)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead |
                UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        }

        return stream;
    }

    /// <summary>
    /// Creates a disk image on macOS and attaches it at the mount point.
    /// </summary>
    /// <returns>Detaches the image and removes it and the mount point.</returns>
    private static async Task<Func<Task>> AttachImageAsync(string mount, long mebibytes)
    {
        string image = mount + ".dmg";
        Func<Task> release = async () =>
        {
            ProcessResult? detached = null;
            for (int attempt = 0; attempt < 5 && !TryDeleteMountPoint(mount); attempt++)
            {
                // Spotlight and fseventsd can hold a newly attached volume briefly, and the last attempt forces it.
                detached = await RunAsync("hdiutil", attempt < 4 ? ["detach", "-quiet", mount] : ["detach", "-quiet", "-force", mount])
                    .ConfigureAwait(false);
                if (detached.ExitCode != 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
            }

            File.Delete(image);
            if (!TryDeleteMountPoint(mount))
            {
                throw new InvalidOperationException($"The disk image at {mount} could not be detached.\n{detached?.StandardError}");
            }
        };
        try
        {
            EnsureSuccess(await RunAsync("hdiutil", ["create", "-quiet", "-size", mebibytes.ToString(CultureInfo.InvariantCulture) + "m",
                "-fs", "HFS+", "-volname", "ankus-test", "-layout", "NONE", image]).ConfigureAwait(false), "hdiutil create");
            // An image that an account attaches ignores ownership unless told otherwise, so every entry would appear to be
            // that account's and a server run as another account could not enter the directories it creates.
            EnsureSuccess(await RunAsync("hdiutil", ["attach", "-quiet", "-nobrowse", "-noautoopen", "-owners", "on", "-mountpoint", mount,
                image]).ConfigureAwait(false), "hdiutil attach");
            return release;
        }
        catch
        {
            await release().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Mounts a <c>tmpfs</c> of the given size at the mount point on Linux through <c>sudo -n</c>.
    /// </summary>
    /// <returns>Unmounts the file system and removes the mount point.</returns>
    private static async Task<Func<Task>> MountTemporaryFileSystemAsync(string mount, long mebibytes)
    {
        Func<Task> release = async () =>
        {
            if (!TryDeleteMountPoint(mount))
            {
                ProcessResult unmounted = await RunAsync("sudo", ["-n", "umount", mount]).ConfigureAwait(false);
                if (!TryDeleteMountPoint(mount))
                {
                    throw new InvalidOperationException($"The file system at {mount} could not be unmounted.\n{unmounted.StandardError}");
                }
            }
        };
        try
        {
            // mode=1777 lets every account create entries and keeps each account's entries its own, as in /tmp.
            string options = $"size={mebibytes.ToString(CultureInfo.InvariantCulture)}m,mode=1777";
            EnsureSuccess(await RunAsync("sudo", ["-n", "mount", "-t", "tmpfs", "-o", options, "ankus-test", mount]).ConfigureAwait(false),
                "sudo -n mount");
            return release;
        }
        catch
        {
            await release().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Creates a virtual disk on Windows, formats it and mounts it at the mount point with <c>diskpart</c>.
    /// </summary>
    /// <returns>Detaches the disk and removes its file and the mount point.</returns>
    [SupportedOSPlatform("windows")]
    private static async Task<Func<Task>> AttachVirtualDiskAsync(string mount, long mebibytes)
    {
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                throw new InvalidOperationException(
                    $"Attaching a virtual disk needs an elevated process. Run elevated, or set {EnvironmentVariable} to a directory of mounted small file systems.");
            }
        }

        string disk = mount + ".vhdx";
        Func<Task> release = async () =>
        {
            ProcessResult? detached = null;
            if (File.Exists(disk))
            {
                // The mount point goes with the disk.
                detached = await RunDiskPartAsync($"select vdisk file=\"{disk}\"\ndetach vdisk noerr\n").ConfigureAwait(false);
                try
                {
                    File.Delete(disk);
                }
                catch (IOException error)
                {
                    throw new InvalidOperationException($"The virtual disk {disk} could not be detached.\n{detached.StandardOutput}", error);
                }
            }

            if (!TryDeleteMountPoint(mount))
            {
                throw new InvalidOperationException($"The virtual disk's mount point {mount} could not be removed.\n{detached?.StandardOutput}");
            }
        };
        try
        {
            EnsureSuccess(await RunDiskPartAsync(
                $"create vdisk file=\"{disk}\" maximum={mebibytes.ToString(CultureInfo.InvariantCulture)} type=expandable\n" +
                $"select vdisk file=\"{disk}\"\nattach vdisk\ncreate partition primary\nformat fs=ntfs label=\"ankus-test\" quick\n" +
                $"assign mount=\"{mount}\"\n").ConfigureAwait(false), "diskpart");
            return release;
        }
        catch
        {
            await release().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Runs a <c>diskpart</c> script from a file, which <c>diskpart</c> requires.
    /// </summary>
    private static async Task<ProcessResult> RunDiskPartAsync(string script)
    {
        string path = System.IO.Path.Join(System.IO.Path.GetTempPath(), "ankus-diskpart-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(path, script).ConfigureAwait(false);
        try
        {
            return await RunAsync("diskpart", ["/s", path]).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Removes a mount point that no file system is attached to, and reports whether it is gone. An attached file
    /// system keeps it.
    /// </summary>
    private static bool TryDeleteMountPoint(string mount)
    {
        try
        {
            Directory.Delete(mount);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Lets every account create entries in a directory, and keeps each account's entries its own, as in <c>/tmp</c>.
    /// </summary>
    private static void ShareWithEveryAccount(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.StickyBit | UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>
    /// Runs a command that creates or detaches a file system to its end, and ends it once two minutes pass.
    /// </summary>
    private static async Task<ProcessResult> RunAsync(string fileName, string[] arguments)
    {
        using var limit = new CancellationTokenSource(s_commandLimit);
        try
        {
            return await ProcessRunner.RunAsync(fileName, arguments, new Dictionary<string, string?>(), limit.Token, workingDirectory: "/")
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            throw new InvalidOperationException($"{fileName} {string.Join(' ', arguments)} did not finish within {s_commandLimit.TotalSeconds} seconds.",
                error);
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException($"{fileName} could not be started. Set {EnvironmentVariable} to a directory of mounted small file systems.", error);
        }
    }

    private static void EnsureSuccess(ProcessResult result, string command)
    {
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{command} failed (exit {result.ExitCode}). Set {EnvironmentVariable} to a directory of mounted small file systems if this " +
                $"process cannot create one.\n{result.StandardOutput}{result.StandardError}");
        }
    }
}
