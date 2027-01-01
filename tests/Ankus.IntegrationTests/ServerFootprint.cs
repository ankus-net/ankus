using System.Diagnostics;
using System.Globalization;
using Ankus.Testing;

namespace Ankus.IntegrationTests;

/// <summary>
/// A test server's postmaster, so a test can check that nothing of the server outlives its cluster: its processes, its
/// System V shared memory segment on Unix, and its data directory's interlock.
/// </summary>
/// <remarks>
/// A postmaster that exits on its own, in any shutdown mode, waits for its other processes, removes its segment and
/// logs <c>database system is shut down</c>. One that is killed does none of that, and macOS allows only 32 segments by
/// default, so each one left behind brings a failing <c>initdb</c> closer.
/// </remarks>
/// <param name="processId">The postmaster's process ID.</param>
/// <param name="postmaster">The postmaster, whose handle keeps Windows from giving its ID to another process, or null.</param>
internal sealed class ServerFootprint(int processId, Process? postmaster) : IDisposable
{
    private const string Starting = "starting PostgreSQL";
    private const string ShutDown = "database system is shut down";

    /// <summary>
    /// Reads the footprint of the server running in a data directory from its <c>postmaster.pid</c>.
    /// </summary>
    /// <param name="dataDirectory">The server's data directory.</param>
    /// <returns>The footprint, which the caller disposes.</returns>
    internal static ServerFootprint Read(string dataDirectory)
    {
        string[] lines = File.ReadAllLines(Path.Join(dataDirectory, "postmaster.pid"));
        int id = int.Parse(lines[0], CultureInfo.InvariantCulture);
        Process process = Process.GetProcessById(id);
        _ = process.SafeHandle;
        return new ServerFootprint(id, process);
    }

    /// <summary>
    /// Reads the footprint of the server that a cluster's log last records starting, for a server whose data directory
    /// is already gone.
    /// </summary>
    /// <param name="cluster">The cluster, whose log remains after disposal.</param>
    /// <returns>The footprint, which the caller disposes.</returns>
    internal static ServerFootprint FromLog(PostgresTestCluster cluster)
    {
        string log = cluster.ReadServerLog();
        int start = log.LastIndexOf(Starting, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, "The server never logged its start.");
        // log_line_prefix is '[%m] [%p] [%c] [%a]: ', so the second field is the postmaster's process ID.
        int line = log.LastIndexOf('\n', start) + 1;
        int open = log.IndexOf("] [", line, StringComparison.Ordinal) + 3;
        int close = log.IndexOf(']', open);
        return new ServerFootprint(int.Parse(log.AsSpan(open, close - open), CultureInfo.InvariantCulture), null);
    }

    /// <summary>
    /// Asserts that the postmaster has exited, that on Unix no segment it created remains, and that it exited on its
    /// own after the cluster's last start.
    /// </summary>
    /// <param name="cluster">The cluster, whose log remains after disposal.</param>
    /// <param name="token">Cancels waiting and listing segments.</param>
    /// <returns>A task completing when the checks pass.</returns>
    internal async Task AssertGoneAsync(PostgresTestCluster cluster, CancellationToken token)
    {
        // pg_ctl stop returns once the postmaster removes postmaster.pid, which it does just before it exits. Without a
        // handle, the log's last line says when it has.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (postmaster is not null)
            {
                await postmaster.WaitForExitAsync(limit.Token);
            }
            else
            {
                while (!HasShutDown(cluster.ReadServerLog()))
                {
                    await Task.Delay(50, limit.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The assertions below report what remains.
        }

        Assert.IsFalse(postmaster is { HasExited: false }, $"Postmaster {processId} is still running.");
        if (!OperatingSystem.IsWindows())
        {
            // Linux and macOS both list a creator column, though at different positions.
            string[] arguments = ["-m", "-p"];
            ProcessResult listing = await ProcessRunner.RunAsync("ipcs", arguments, new Dictionary<string, string?>(), token);
            listing.EnsureSuccess("ipcs", arguments);
            string[][] rows = [.. listing.StandardOutput.Split('\n').Select(row => row.Split(' ', StringSplitOptions.RemoveEmptyEntries))];
            int header = Array.FindIndex(rows, row => row.Contains("cpid", StringComparer.OrdinalIgnoreCase));
            Assert.IsGreaterThanOrEqualTo(0, header, $"ipcs listed no creators:\n{listing.StandardOutput}");
            int column = Array.FindIndex(rows[header], field => field.Equals("cpid", StringComparison.OrdinalIgnoreCase));
            string creator = processId.ToString(CultureInfo.InvariantCulture);
            Assert.DoesNotContain(row => row.Length > column && row[column] == creator, rows.Skip(header + 1),
                $"A shared memory segment that postmaster {creator} created remains:\n{listing.StandardOutput}");
        }

        Assert.IsTrue(HasShutDown(cluster.ReadServerLog()), $"Postmaster {processId} did not log its shutdown.");
    }

    /// <inheritdoc/>
    public void Dispose() => postmaster?.Dispose();

    private static bool HasShutDown(string log)
    {
        int start = log.LastIndexOf(Starting, StringComparison.Ordinal);
        return start >= 0 && log.AsSpan(start).Contains(ShutDown, StringComparison.Ordinal);
    }
}
