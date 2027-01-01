using System.Diagnostics;
using System.Globalization;
using Ankus.Testing;

namespace Ankus.IntegrationTests;

/// <summary>
/// A running test server's postmaster and, on Unix, the System V shared memory segment it created, read from the data
/// directory's <c>postmaster.pid</c>, so a test can check that nothing of the server outlives its cluster.
/// </summary>
/// <remarks>
/// A postmaster that exits on its own, in any shutdown mode, waits for its other processes, removes its segment and
/// logs <c>database system is shut down</c>. One that is killed does none of that, and macOS allows only 32 segments by
/// default, so each one left behind brings a failing <c>initdb</c> closer.
/// </remarks>
/// <param name="postmaster">The postmaster, whose handle keeps Windows from giving its ID to another process.</param>
/// <param name="segment">The segment's key and ID, or null on Windows.</param>
internal sealed class ServerFootprint(Process postmaster, (ulong Key, ulong Id)? segment) : IDisposable
{
    private const string ShutDown = "database system is shut down";

    /// <summary>
    /// Reads the footprint of the server running in a data directory, after it has created its shared memory.
    /// </summary>
    /// <param name="dataDirectory">The server's data directory.</param>
    /// <returns>The footprint, which the caller disposes.</returns>
    internal static ServerFootprint Read(string dataDirectory)
    {
        string[] lines = File.ReadAllLines(Path.Join(dataDirectory, "postmaster.pid"));
        Process process = Process.GetProcessById(int.Parse(lines[0], CultureInfo.InvariantCulture));
        _ = process.SafeHandle;
        (ulong Key, ulong Id)? created = null;
        if (!OperatingSystem.IsWindows())
        {
            // The seventh line holds the key and ID that PostgreSQL records once it has created the segment.
            Assert.IsGreaterThanOrEqualTo(7, lines.Length);
            string[] fields = lines[6].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            created = (ulong.Parse(fields[0], CultureInfo.InvariantCulture), ulong.Parse(fields[1], CultureInfo.InvariantCulture));
        }

        return new ServerFootprint(process, created);
    }

    /// <summary>
    /// Asserts that the postmaster has exited, that its segment is gone, and that it exited on its own after the
    /// cluster's last start.
    /// </summary>
    /// <param name="cluster">The disposed cluster, whose log remains.</param>
    /// <param name="token">Cancels waiting and listing segments.</param>
    /// <returns>A task completing when the checks pass.</returns>
    internal async Task AssertGoneAsync(PostgresTestCluster cluster, CancellationToken token)
    {
        // pg_ctl stop returns once the postmaster removes postmaster.pid, the last thing it does before it exits.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        await postmaster.WaitForExitAsync(limit.Token);
        if (segment is (ulong key, ulong id))
        {
            string[] arguments = ["-m"];
            ProcessResult listing = await ProcessRunner.RunAsync("ipcs", arguments, new Dictionary<string, string?>(), token);
            listing.EnsureSuccess("ipcs", arguments);
            string shmid = id.ToString(CultureInfo.InvariantCulture);
            // Linux lists the key before the ID and macOS after it, both in hexadecimal.
            bool remains = listing.StandardOutput.Split('\n').Any(line =>
            {
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Contains(shmid) && fields.Any(field => field.StartsWith("0x", StringComparison.Ordinal) &&
                    ulong.TryParse(field.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value) &&
                    value == key);
            });
            Assert.IsFalse(remains, $"Shared memory segment {shmid} with key {key} remains:\n{listing.StandardOutput}");
        }

        string log = cluster.ReadServerLog();
        int start = log.LastIndexOf("starting PostgreSQL", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start);
        Assert.Contains(ShutDown, log[start..]);
    }

    /// <inheritdoc/>
    public void Dispose() => postmaster.Dispose();
}
