namespace Ankus.Testing;

/// <summary>
/// Selects how <see cref="PostgresTestCluster.StopAsync(PostgresShutdownMode, System.Threading.CancellationToken)"/> stops
/// the server, as <c>pg_ctl stop -m</c> does.
/// </summary>
public enum PostgresShutdownMode
{
    /// <summary>
    /// Refuses new connections and waits for every client to disconnect before shutting down.
    /// </summary>
    Smart,

    /// <summary>
    /// Rolls back open transactions, disconnects clients and shuts down cleanly with a checkpoint.
    /// </summary>
    Fast,

    /// <summary>
    /// Ends every server process at once without a checkpoint, so the next start runs crash recovery, as after a power
    /// failure. Committed transactions survive; open ones are lost.
    /// </summary>
    Immediate,
}
