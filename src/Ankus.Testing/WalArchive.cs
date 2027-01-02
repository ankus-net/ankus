using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// A directory that one cluster's <c>archive_command</c> copies finished WAL segments to, as PostgreSQL's TAP clusters
/// archive with <c>has_archiving</c>. The cluster that writes it, its backups and the clusters that restore from it
/// share it, and the last of them to be disposed deletes it.
/// </summary>
/// <param name="account">The account that owns the directory and runs the server that writes it.</param>
/// <param name="directory">The archive's absolute path.</param>
internal sealed class WalArchive(PostgresServerAccount account, string directory)
{
    /// <summary>
    /// The clusters and backups that still use the archive.
    /// </summary>
    private int _references = 1;

    /// <summary>
    /// Gets the archive's absolute path.
    /// </summary>
    internal string Directory { get; } = directory;

    /// <summary>
    /// Gets the <c>archive_command</c> that copies a finished segment into the archive, replacing a copy a crash left
    /// behind, as the TAP framework's does.
    /// </summary>
    internal string ArchiveCommand => OperatingSystem.IsWindows()
        ? $"copy /Y \"%p\" \"{WindowsPath}\\%f\""
        : $"cp %p {UnixPath}/%f";

    /// <summary>
    /// Gets the <c>restore_command</c> that copies a segment or timeline history file out of the archive. It fails for
    /// a file the archive lacks, which ends archive recovery or makes a standby stream instead.
    /// </summary>
    internal string RestoreCommand => OperatingSystem.IsWindows()
        ? $"copy /Y \"{WindowsPath}\\%f\" \"%p\""
        : $"cp {UnixPath}/%f %p";

    /// <summary>
    /// Gets the <c>restore_command</c> of a cluster whose source has no archive, which finds no file, so archive
    /// recovery replays only the WAL in the data directory. The command means the same to <c>sh</c> and <c>cmd</c>.
    /// </summary>
    internal static string EmptyRestoreCommand => "exit 1";

    /// <summary>
    /// Gets the directory for a command that <c>sh</c> runs, quoted, with PostgreSQL's <c>%</c> escaped.
    /// </summary>
    private string UnixPath => PostgresTestCluster.ShellQuote(Directory).Replace("%", "%%", StringComparison.Ordinal);

    /// <summary>
    /// Gets the directory for a command that <c>cmd</c> runs inside double quotes. Windows paths never contain a quote,
    /// and <see cref="CreateAsync"/> rejects a percent sign, which <c>cmd</c> would expand.
    /// </summary>
    private string WindowsPath => Directory.TrimEnd('\\');

    /// <summary>
    /// Creates an empty archive owned by the server's account.
    /// </summary>
    /// <param name="account">The account that owns the directory.</param>
    /// <param name="directory">The archive's absolute path.</param>
    /// <param name="cancellationToken">Cancels creation.</param>
    /// <returns>The archive, used once by the cluster that writes it.</returns>
    /// <exception cref="NotSupportedException">A Windows path contains a percent sign.</exception>
    internal static async Task<WalArchive> CreateAsync(PostgresServerAccount account, string directory, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() && directory.Contains('%', StringComparison.Ordinal))
        {
            throw new NotSupportedException($"A WAL archive path on Windows cannot contain '%', which cmd expands: {directory}");
        }

        try
        {
            await account.CreateDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Another account's mkdir can create the directory and still be canceled before it returns.
            account.DeleteDirectory(directory);
            throw;
        }

        return new WalArchive(account, directory);
    }

    /// <summary>
    /// Records another cluster or backup that uses the archive.
    /// </summary>
    /// <returns>This archive, which the new user releases.</returns>
    /// <exception cref="ObjectDisposedException">Every earlier user released the archive, which is deleted.</exception>
    internal WalArchive Acquire()
    {
        int references = Volatile.Read(ref _references);
        while (true)
        {
            ObjectDisposedException.ThrowIf(references == 0, this);
            int seen = Interlocked.CompareExchange(ref _references, references + 1, references);
            if (seen == references)
            {
                return this;
            }

            references = seen;
        }
    }

    /// <summary>
    /// Ends one user's use of the archive and deletes it after the last.
    /// </summary>
    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            account.DeleteDirectory(Directory);
        }
    }
}
