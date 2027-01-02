using System.Diagnostics;
using System.Globalization;
using System.Text;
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
    /// Finds the footprint of a postmaster that is starting in a data directory from the process list, for a server
    /// that has not yet written <c>postmaster.pid</c>.
    /// </summary>
    /// <param name="dataDirectory">The server's data directory, whose name is unique.</param>
    /// <param name="token">Cancels listing processes.</param>
    /// <returns>The footprint, which the caller disposes.</returns>
    internal static async Task<ServerFootprint> FindStartingAsync(string dataDirectory, CancellationToken token)
    {
        string fileName;
        string[] arguments;
        if (OperatingSystem.IsWindows())
        {
            // .NET does not read another process's command line on Windows, and CIM does.
            const string Script = "Get-CimInstance Win32_Process -Filter \"Name = 'postgres.exe'\" | " +
                "ForEach-Object { '{0} {1}' -f $_.ProcessId, $_.CommandLine }";
            fileName = "powershell.exe";
            arguments = ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script))];
        }
        else
        {
            fileName = "ps";
            arguments = ["-A", "-ww", "-o", "pid=", "-o", "args="];
        }

        ProcessResult listing = await ListAsync(fileName, arguments, token);
        // pg_ctl names the data directory on the postmaster's command line, and on Unix the postmaster keeps the
        // command line until it starts other processes, which change their own.
        string name = Path.GetFileName(dataDirectory);
        int[] postmasters =
        [
            .. listing.StandardOutput.Split('\n')
                .Select(static line => line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
                .Where(fields => fields.Length == 2 && fields[1].Contains(name, StringComparison.Ordinal) &&
                    (OperatingSystem.IsWindows() || Path.GetFileName(fields[1].Split(' ')[0]) == "postgres"))
                .Select(static fields => int.Parse(fields[0], CultureInfo.InvariantCulture)),
        ];
        int id = Assert.ContainsSingle(postmasters, $"No single postmaster runs in {dataDirectory}:\n{listing.StandardOutput}");
        Process process = Process.GetProcessById(id);
        _ = process.SafeHandle;
        return new ServerFootprint(id, process);
    }

    /// <summary>
    /// Finds the footprint of the <c>postgres</c> process that an <c>initdb</c> runs from the process list, for an
    /// <c>initdb</c> that is creating a data directory in a given base directory.
    /// </summary>
    /// <remarks>
    /// <c>initdb</c> names the data directory on its own command line and passes it to <c>postgres</c> through
    /// <c>PGDATA</c>, so the process is found below the outermost <c>initdb</c> that names it.
    /// </remarks>
    /// <param name="dataDirectoryBase">The directory that holds the new data directory, whose name is unique.</param>
    /// <param name="token">Cancels listing processes.</param>
    /// <returns>The footprint, which the caller disposes.</returns>
    internal static async Task<ServerFootprint> FindInitDbServerAsync(string dataDirectoryBase, CancellationToken token)
    {
        string fileName;
        string[] arguments;
        if (OperatingSystem.IsWindows())
        {
            const string Script = "Get-CimInstance Win32_Process | " +
                "ForEach-Object { '{0} {1} {2} {3}' -f $_.ProcessId, $_.ParentProcessId, $_.Name, $_.CommandLine }";
            fileName = "powershell.exe";
            arguments = ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script))];
        }
        else
        {
            fileName = "ps";
            // On macOS comm is the executable's path cut to 16 characters, and ucomm is its name on both systems.
            arguments = ["-A", "-ww", "-o", "pid=", "-o", "ppid=", "-o", "ucomm=", "-o", "args="];
        }

        ProcessResult listing = await ListAsync(fileName, arguments, token);
        (int Process, int Parent, string Name, string Arguments)[] processes =
        [
            .. listing.StandardOutput.Split('\n')
                .Select(static line => line.Trim().Split(' ', 4, StringSplitOptions.RemoveEmptyEntries))
                .Where(static fields => fields.Length >= 3 && int.TryParse(fields[0], CultureInfo.InvariantCulture, out _) &&
                    int.TryParse(fields[1], CultureInfo.InvariantCulture, out _))
                .Select(static fields => (int.Parse(fields[0], CultureInfo.InvariantCulture), int.Parse(fields[1], CultureInfo.InvariantCulture),
                    Path.GetFileNameWithoutExtension(fields[2]), fields.Length == 4 ? fields[3] : string.Empty)),
        ];
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dataDirectoryBase));
        HashSet<int> initDbs =
        [
            .. processes.Where(process => process.Name == "initdb" && process.Arguments.Contains(name, StringComparison.Ordinal))
                .Select(static process => process.Process),
        ];
        // On Windows initdb starts itself again with a restricted token and waits for that copy.
        int initDb = Assert.ContainsSingle(
            [.. processes.Where(process => initDbs.Contains(process.Process) && !initDbs.Contains(process.Parent)).Select(static process => process.Process)],
            $"No single initdb runs in {dataDirectoryBase}:\n{listing.StandardOutput}");
        var below = new HashSet<int> { initDb };
        for (int count = 0; count != below.Count;)
        {
            count = below.Count;
            below.UnionWith(processes.Where(process => below.Contains(process.Parent)).Select(static process => process.Process));
        }

        int id = Assert.ContainsSingle(
            [.. processes.Where(process => process.Name == "postgres" && below.Contains(process.Process)).Select(static process => process.Process)],
            $"No single postgres runs below initdb {initDb}:\n{listing.StandardOutput}");
        Process server = Process.GetProcessById(id);
        _ = server.SafeHandle;
        return new ServerFootprint(id, server);
    }

    /// <summary>
    /// Asserts that the postmaster has exited, or does within two seconds, and that on Unix no segment it created
    /// remains, for a server that should have ended already and whose log does not record it, such as one ended before
    /// it wrote <c>postmaster.pid</c> or one that <c>pg_upgrade</c> started.
    /// </summary>
    /// <remarks>
    /// A postmaster whose data directory is deleted under it keeps running until one of its processes fails to write
    /// there, which took about 15 seconds on Linux, and then exits on its own and removes its segment, so only the
    /// time it takes tells that nothing stopped it.
    /// </remarks>
    /// <param name="token">Cancels waiting and listing segments.</param>
    /// <returns>A task completing when the checks pass.</returns>
    internal Task AssertGoneAsync(CancellationToken token)
    {
        Assert.IsNotNull(postmaster, "A footprint without the postmaster's handle needs the cluster's log.");
        return CheckGoneAsync(null, TimeSpan.FromSeconds(2), token);
    }

    /// <summary>
    /// Asserts that the postmaster has exited, that on Unix no segment it created remains, and that it exited on its
    /// own after the cluster's last start.
    /// </summary>
    /// <param name="cluster">The cluster, whose log remains after disposal.</param>
    /// <param name="token">Cancels waiting and listing segments.</param>
    /// <returns>A task completing when the checks pass.</returns>
    internal Task AssertGoneAsync(PostgresTestCluster cluster, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        return CheckGoneAsync(cluster, TimeSpan.FromSeconds(30), token);
    }

    /// <summary>
    /// Waits for the postmaster to exit, asserts that it has and that on Unix no segment it created remains, and, given
    /// the cluster, that its log records the shutdown.
    /// </summary>
    /// <param name="cluster">The cluster whose log records the server, or null.</param>
    /// <param name="wait">How long the postmaster may take to exit.</param>
    /// <param name="token">Cancels waiting and listing segments.</param>
    /// <returns>A task completing when the checks pass.</returns>
    private async Task CheckGoneAsync(PostgresTestCluster? cluster, TimeSpan wait, CancellationToken token)
    {
        // pg_ctl stop returns once the postmaster removes postmaster.pid, which it does just before it exits. Without a
        // handle, the log's last line says when it has.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(wait);
        try
        {
            if (postmaster is not null)
            {
                await postmaster.WaitForExitAsync(limit.Token);
            }
            else if (cluster is not null)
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
            (int count, string listing) = await CountSegmentsAsync(token);
            Assert.AreEqual(0, count, $"A shared memory segment that postmaster {processId} created remains:\n{listing}");
        }

        if (cluster is not null)
        {
            Assert.IsTrue(HasShutDown(cluster.ReadServerLog()), $"Postmaster {processId} did not log its shutdown.");
        }
    }

    /// <summary>
    /// Asserts on Unix that the process has created a shared memory segment, as a server has once it is past its start.
    /// </summary>
    /// <param name="token">Cancels listing segments.</param>
    /// <returns>A task completing when the check passes.</returns>
    internal async Task AssertHasSegmentAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
        {
            (int count, string listing) = await CountSegmentsAsync(token);
            Assert.AreEqual(1, count, $"Process {processId} did not create a single shared memory segment:\n{listing}");
        }
    }

    /// <inheritdoc/>
    public void Dispose() => postmaster?.Dispose();

    /// <summary>
    /// Counts the System V shared memory segments that the process created.
    /// </summary>
    private async Task<(int Count, string Listing)> CountSegmentsAsync(CancellationToken token)
    {
        // Linux and macOS both list a creator column, though at different positions.
        string[] arguments = ["-m", "-p"];
        ProcessResult listing = await ListAsync("ipcs", arguments, token);
        string[][] rows = [.. listing.StandardOutput.Split('\n').Select(row => row.Split(' ', StringSplitOptions.RemoveEmptyEntries))];
        int header = Array.FindIndex(rows, row => row.Contains("cpid", StringComparer.OrdinalIgnoreCase));
        Assert.IsGreaterThanOrEqualTo(0, header, $"ipcs listed no creators:\n{listing.StandardOutput}");
        int column = Array.FindIndex(rows[header], field => field.Equals("cpid", StringComparison.OrdinalIgnoreCase));
        string creator = processId.ToString(CultureInfo.InvariantCulture);
        return (rows.Skip(header + 1).Count(row => row.Length > column && row[column] == creator), listing.StandardOutput);
    }

    /// <summary>
    /// Runs a command that lists processes or segments, failing once two minutes pass.
    /// </summary>
    private static async Task<ProcessResult> ListAsync(string fileName, string[] arguments, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        ProcessResult listing = await ProcessRunner.RunAsync(fileName, arguments, new Dictionary<string, string?>(), limit.Token);
        listing.EnsureSuccess(fileName, arguments);
        return listing;
    }

    private static bool HasShutDown(string log)
    {
        int start = log.LastIndexOf(Starting, StringComparison.Ordinal);
        return start >= 0 && log.AsSpan(start).Contains(ShutDown, StringComparison.Ordinal);
    }
}
