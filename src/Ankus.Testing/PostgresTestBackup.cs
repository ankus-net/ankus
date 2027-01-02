using System;
using System.Threading;
using System.Threading.Tasks;
using Ankus.PgConfig;

namespace Ankus.Testing;

/// <summary>
/// Owns a base backup that <c>pg_basebackup</c> took of a running cluster, or a copy of a stopped cluster's data
/// directory, from which new clusters start.
/// </summary>
/// <remarks>
/// Each cluster started from it gets its own copy, so one backup can start several. Disposal deletes the backup, and the
/// source's WAL archive once nothing else uses it; clusters already started keep their data.
/// </remarks>
public sealed class PostgresTestBackup : IAsyncDisposable
{
    private readonly PostgresTestCluster _source;

    /// <summary>
    /// The source's WAL archive, held so clusters started from the backup can restore from it after the source is gone.
    /// </summary>
    private readonly WalArchive? _archive;

    private int _disposed;

    /// <summary>
    /// Initializes a backup that its source has written.
    /// </summary>
    /// <param name="source">The cluster the backup came from.</param>
    /// <param name="dataDirectory">The backup's directory, owned by the source's server account.</param>
    /// <param name="archive">The source's WAL archive, already acquired for the backup, or null.</param>
    /// <param name="isBaseBackup">Whether <c>pg_basebackup</c> took the backup of a running server.</param>
    internal PostgresTestBackup(PostgresTestCluster source, string dataDirectory, WalArchive? archive, bool isBaseBackup)
    {
        _source = source;
        DataDirectory = dataDirectory;
        _archive = archive;
        IsBaseBackup = isBaseBackup;
    }

    /// <summary>
    /// Gets the backup's directory, a data directory that only the server's account can read.
    /// </summary>
    public string DataDirectory { get; }

    /// <summary>
    /// Gets the installation whose server starts clusters from the backup, which is the source's.
    /// </summary>
    public PostgresInstallation Installation => _source.Installation;

    /// <summary>
    /// Gets whether <c>pg_basebackup</c> took the backup of a running server, which leaves a <c>backup_label</c>.
    /// Otherwise it is a copy of a stopped server's data directory.
    /// </summary>
    public bool IsBaseBackup { get; }

    /// <summary>
    /// Gets the WAL archive of the backup's source, or null.
    /// </summary>
    internal WalArchive? Archive => _archive;

    /// <summary>
    /// Starts a new cluster from a copy of the backup and waits until it is ready.
    /// </summary>
    /// <remarks>
    /// The cluster keeps the source's settings, users, databases, <c>pg_hba.conf</c> lines and TLS files, and gets its
    /// own data directory, socket directory, password file and server log, which disposal treats as any cluster's. Its
    /// <c>restore_command</c> reads the source's WAL archive, and when the source archives, the new cluster archives into
    /// an archive of its own. <see cref="PostgresRecoveryMode.Standby"/> streams from the source's port. A start
    /// with a recovery target returns once recovery reaches it, and archive recovery without one returns after recovery
    /// ends, so the cluster accepts writes. A start that fails or outlasts
    /// <see cref="PostgresTestClusterOptions.StartupTimeout"/> throws <see cref="InvalidOperationException"/> with the
    /// server log and removes the new data directory.
    /// </remarks>
    /// <param name="options">How the cluster recovers and its port, or null for crash recovery on an automatic port.</param>
    /// <param name="cancellationToken">Cancels copying and startup.</param>
    /// <returns>The cluster, owned by the caller. After a <see cref="PostgresRecoveryTargetAction.Shutdown"/> target, it is stopped.</returns>
    /// <exception cref="ArgumentException">The options are invalid, such as a recovery target for crash recovery.</exception>
    /// <exception cref="InvalidOperationException">PostgreSQL failed to start or recover.</exception>
    /// <exception cref="ObjectDisposedException">The backup is disposed.</exception>
    public Task<PostgresTestCluster> StartClusterAsync(PostgresTestRestoreOptions? options = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _source.StartFromBackupAsync(this, options ?? new PostgresTestRestoreOptions(), cancellationToken);
    }

    /// <summary>
    /// Deletes the backup. Clusters started from it keep their own data.
    /// </summary>
    /// <returns>A completed task after deletion.</returns>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                _source.Account.DeleteDirectory(DataDirectory);
            }
            finally
            {
                _archive?.Release();
            }
        }

        return ValueTask.CompletedTask;
    }
}
