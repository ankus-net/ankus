using System.Globalization;

namespace Ankus.TestExtension;

/// <summary>
/// Runs a background worker that waits on a connection, so a test can stop or cancel it during each kind of wait.
/// </summary>
public static class ReplicationWorkerFunctions
{
    /// <summary>
    /// Starts a worker for a row of the <c>replication_worker_job</c> table, which names the wait and the connection
    /// string. A worker that fails exits with code 1, so PostgreSQL restarts it after a second and the row counts
    /// another start; a worker that stops cleanly exits with code 0 and is not restarted.
    /// </summary>
    /// <param name="job">The row's ID.</param>
    /// <returns>The worker's process ID.</returns>
    [PgFunction]
    public static int ReplicationWorkerStart(int job)
    {
        (uint database, uint user) = Spi.ExecuteScalars<uint, uint>(
            "SELECT d.oid, r.oid FROM pg_database d, pg_roles r WHERE d.datname = current_database() AND r.rolname = current_user");
        PgBackgroundWorkerOptions options = new("ankus replication worker " + job.ToString(CultureInfo.InvariantCulture), "Ankus.TestExtension",
            nameof(ReplicationWorker))
        {
            Type = "ankus replication worker",
            DatabaseAccess = true,
            Argument = ((nuint)database << 32) | user,
            Extra = job.ToString(CultureInfo.InvariantCulture),
            RestartDelay = TimeSpan.FromSeconds(1),
            NotifyProcessId = Environment.ProcessId,
        };
        if (!PgBackgroundWorker.TryStart(options, out PgBackgroundWorkerHandle? worker))
        {
            throw new PgException(PgSqlStates.ConfigurationLimitExceeded, "No background worker slot is free.");
        }

        using (worker)
        {
            PgBackgroundWorkerState started = worker.WaitForStartup();
            return started is { Status: PgBackgroundWorkerStatus.Started, ProcessId: int pid }
                ? pid
                : throw new InvalidOperationException("The worker did not start: " + started.Status);
        }
    }

    /// <summary>
    /// Runs the wait its job names until it ends or PostgreSQL asks the worker to stop. A canceled wait reconnects and
    /// records the later query's result in the job's row.
    /// </summary>
    /// <param name="argument">The database OID in the high 32 bits and the user OID in the low 32 bits.</param>
    [PgBackgroundWorker]
    public static void ReplicationWorker(nuint argument)
    {
        PgBackgroundWorker.Connect(unchecked((uint)((ulong)argument >> 32)), unchecked((uint)argument));
        int job = int.Parse(PgBackgroundWorker.Extra, CultureInfo.InvariantCulture);
        (string? mode, string? connection) = PgBackgroundWorker.RunTransaction(() => Spi.ExecuteScalars<string?, string?>(
            "UPDATE replication_worker_job SET starts = starts + 1 WHERE id = $1 RETURNING mode, connection", SpiParameter.Create(job)));
        if (mode is null || connection is null)
        {
            return;
        }

        try
        {
            Wait(mode, connection);
        }
        catch (PgQueryCanceledException) when (mode == "cancel" && PgBackgroundWorker.CanContinue)
        {
            using PgReplicationConnection again = PgReplicationConnection.Connect(connection, "ankus_worker_again", replication: false);
            string? value = again.Query("SELECT 'recovered'", 1, TimeSpan.FromSeconds(60))[0][0];
            PgBackgroundWorker.RunTransaction(() => Spi.Execute("UPDATE replication_worker_job SET outcome = $2 WHERE id = $1",
                SpiParameter.Create(job), SpiParameter.Create(value)));
        }
        catch (OperationCanceledException) when (!PgBackgroundWorker.CanContinue)
        {
            // The wait ended because PostgreSQL asked the worker to stop, and it closed the connection.
        }
    }

    /// <summary>
    /// Waits in the way the mode names: connecting, running a command, sending rows or ending a copy. The connection
    /// clears its search path, as replication connections do, so the copy names the table's schema.
    /// </summary>
    private static void Wait(string mode, string connection)
    {
        using PgReplicationConnection remote = PgReplicationConnection.Connect(connection, "ankus_worker_" + mode, replication: false);
        switch (mode)
        {
            case "connect":
                throw new InvalidOperationException("The connection opened.");
            case "execute" or "cancel":
                remote.Execute("SELECT pg_sleep(600)", Timeout.InfiniteTimeSpan);
                break;
            case "query":
                _ = remote.Query("SELECT pg_sleep(600)::text", 1, Timeout.InfiniteTimeSpan);
                break;
            case "send":
                remote.StartCopy("COPY public.replication_worker_blocked FROM STDIN");
                byte[] rows = ReplicationConnectionFunctions.Rows();
                for (long sent = 0; sent < 1L << 30; sent += rows.Length)
                {
                    remote.Send(rows);
                }

                break;
            case "endcopy":
                remote.StartCopy("COPY public.replication_worker_blocked FROM STDIN");
                remote.Send("row\n"u8);
                _ = remote.EndCopy();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown wait.");
        }

        throw new InvalidOperationException("The wait ended without a stop.");
    }
}
