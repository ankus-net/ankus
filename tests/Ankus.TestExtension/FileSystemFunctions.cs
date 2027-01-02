using System.Globalization;

namespace Ankus.TestExtension;

/// <summary>
/// Reads file system space and the WAL directory through <see cref="PgFileSystem"/>, so the integration tests can
/// compare the backend's answers with what the operating system's own tools report.
/// </summary>
[PgSchema("file_system")]
public static class FileSystemFunctions
{
    /// <summary>
    /// Reads the space of the file system that holds a path, or the exception that reading it raised.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The total size, free space and available space separated by bars, or the exception's type name,
    /// <see cref="Exception.HResult"/> and message.</returns>
    [PgFunction]
    public static string Space(string path)
    {
        try
        {
            PgFileSystemSpace space = PgFileSystem.GetSpace(path);
            return string.Create(CultureInfo.InvariantCulture, $"{space.TotalSize}|{space.TotalFreeSpace}|{space.AvailableFreeSpace}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{exception.GetType().Name}|{exception.HResult}|{exception.Message}");
        }
    }

    /// <summary>
    /// Reads the space of the file system that holds a path and lets a failure leave the function.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The total size.</returns>
    [PgFunction]
    public static long TotalSize(string path) => PgFileSystem.GetSpace(path).TotalSize;

    /// <summary>
    /// Gets the directory that holds the server's write-ahead log.
    /// </summary>
    /// <returns>The resolved <c>pg_wal</c> directory.</returns>
    [PgFunction]
    public static string WalDirectory() => PgFileSystem.GetWalDirectory();
}
