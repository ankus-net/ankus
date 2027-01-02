using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// Owns a checkpoint of a running cluster's server processes, which CRIU took with their memory, and of the data
/// directory as it was at that moment. <see cref="PostgresTestCluster.RevertAsync(PostgresTestProcessCheckpoint, CancellationToken)"/>
/// brings both back.
/// </summary>
/// <remarks>
/// The checkpoint is a directory beside the cluster's data directory, and disposal deletes it. A cluster can revert to
/// the same checkpoint more than once.
/// </remarks>
/// <param name="cluster">The cluster whose server was checkpointed.</param>
/// <param name="directory">The checkpoint's directory.</param>
/// <param name="postmaster">The checkpointed postmaster's process ID.</param>
/// <param name="startTime">The checkpointed postmaster's start time, in Unix seconds, as <c>postmaster.pid</c> records it.</param>
public sealed class PostgresTestProcessCheckpoint(PostgresTestCluster cluster, string directory, int postmaster, long startTime)
    : IAsyncDisposable
{
    private int _disposed;

    /// <summary>
    /// Gets the cluster whose server was checkpointed.
    /// </summary>
    public PostgresTestCluster Cluster { get; } = cluster;

    /// <summary>
    /// Gets the checkpointed postmaster's process ID, which a revert restores.
    /// </summary>
    public int PostmasterProcessId { get; } = postmaster;

    /// <summary>
    /// Gets the checkpoint's directory, which holds CRIU's images and the copies of the data directory and
    /// write-ahead log.
    /// </summary>
    internal string Directory { get; } = directory;

    /// <summary>
    /// Gets the checkpointed postmaster's start time, in Unix seconds.
    /// </summary>
    internal long StartTime { get; } = startTime;

    /// <summary>
    /// Gets whether the checkpoint has been disposed.
    /// </summary>
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Deletes the checkpoint.
    /// </summary>
    /// <returns>A task completing after deletion.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await PostgresTestCluster.DeleteCheckpointDirectoryAsync(Directory).ConfigureAwait(false);
        }
    }
}
