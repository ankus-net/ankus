using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// Removes the System V shared memory segments that killed PostgreSQL processes left behind on Linux and macOS.
/// </summary>
/// <remarks>
/// A server that exits on its own removes its segment, and one that is killed leaves it, where it counts against the
/// system's limit until it is removed. macOS allows only 32 segments by default.
/// </remarks>
internal static class SharedMemorySegments
{
    /// <summary>
    /// How long listing or removing segments may take.
    /// </summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Removes the segments that the given processes created, once they have exited.
    /// </summary>
    /// <param name="account">The account that ran the processes and owns their segments.</param>
    /// <param name="creators">The IDs of the exited processes.</param>
    /// <returns>A task completing once the segments are removed.</returns>
    /// <exception cref="InvalidOperationException"><c>ipcs</c> or <c>ipcrm</c> failed, or took over two minutes.</exception>
    internal static async Task RemoveAsync(PostgresServerAccount account, IReadOnlyCollection<int> creators)
    {
        if (creators.Count == 0 || OperatingSystem.IsWindows())
        {
            return;
        }

        using var limit = new CancellationTokenSource(s_limit);
        try
        {
            // Linux and macOS both list each segment's ID and creator, under different headers and at different positions.
            string[] arguments = ["-m", "-p"];
            ProcessResult listing = await ProcessRunner.RunAsync("ipcs", arguments, new Dictionary<string, string?>(), limit.Token)
                .ConfigureAwait(false);
            listing.EnsureSuccess("ipcs", arguments);
            string[][] rows = [.. listing.StandardOutput.Split('\n').Select(static row => row.Split(' ', StringSplitOptions.RemoveEmptyEntries))];
            int header = Array.FindIndex(rows, static row => row.Contains("cpid", StringComparer.OrdinalIgnoreCase));
            if (header < 0)
            {
                throw new InvalidOperationException($"ipcs listed no segment creators:\n{listing.StandardOutput}");
            }

            int id = Array.FindIndex(rows[header], static field => field is "shmid" or "ID");
            int creator = Array.FindIndex(rows[header], static field => field.Equals("cpid", StringComparison.OrdinalIgnoreCase));
            string[] removed =
            [
                .. rows.Skip(header + 1)
                    .Where(row => row.Length > Math.Max(id, creator) &&
                        int.TryParse(row[creator], NumberStyles.None, CultureInfo.InvariantCulture, out int process) && creators.Contains(process))
                    .SelectMany(row => new[] { "-m", row[id] }),
            ];
            if (removed.Length == 0)
            {
                return;
            }

            ProcessResult removal = await account.RunAsync("ipcrm", removed, new Dictionary<string, string?>(), limit.Token).ConfigureAwait(false);
            removal.EnsureSuccess("ipcrm", removed);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Removing shared memory segments did not finish within {s_limit.TotalSeconds} seconds.");
        }
    }
}
