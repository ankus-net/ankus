using System.Globalization;
using System.Text;
using Ankus.Testing;

namespace Ankus.IntegrationTests;

/// <summary>
/// Reads the size and free space of the file system that holds a directory, including one mounted in a folder.
/// </summary>
/// <remarks>
/// On Windows, <see cref="DriveInfo"/> reads the drive that a path's letter names, and a volume mounted in a folder of
/// that drive reports the drive's space. Windows Management Instrumentation lists each volume with its mount path, so
/// the volume whose path is the longest prefix of the directory's holds it.
/// </remarks>
internal static class VolumeSpace
{
    /// <summary>
    /// Reads the file system's size and the space left on it for this account.
    /// </summary>
    /// <param name="path">A directory on the file system.</param>
    /// <param name="token">Cancels the query on Windows.</param>
    /// <returns>The size and available space in bytes.</returns>
    internal static async Task<(long Total, long Available)> ReadAsync(string path, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
        {
            var drive = new DriveInfo(path);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }

        const string Script = "Get-CimInstance Win32_Volume | Where-Object { $_.Name } | " +
            "ForEach-Object { '{0}|{1}|{2}' -f $_.Name, $_.Capacity, $_.FreeSpace }";
        string[] arguments = ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script))];
        ProcessResult listing = await ProcessRunner.RunAsync("powershell.exe", arguments, new Dictionary<string, string?>(), token);
        listing.EnsureSuccess("powershell.exe", arguments);
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        string[] volume = listing.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => line.Split('|'))
            .Where(fields => fields.Length == 3 && directory.StartsWith(fields[0], StringComparison.OrdinalIgnoreCase))
            .MaxBy(static fields => fields[0].Length) ?? throw new InvalidOperationException($"No volume holds {path}:\n{listing.StandardOutput}");
        return (long.Parse(volume[1], CultureInfo.InvariantCulture), long.Parse(volume[2], CultureInfo.InvariantCulture));
    }
}
