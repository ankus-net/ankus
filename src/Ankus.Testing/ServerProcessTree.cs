using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// Reads the process table on Linux and macOS to find the processes of a <c>pg_ctl start</c> or of <c>pg_upgrade</c>
/// and to tell when they have stopped.
/// </summary>
internal static class ServerProcessTree
{
    /// <summary>
    /// Lists a process and its descendants, leaving out those running as root. PostgreSQL refuses to run as root, so
    /// those are <c>sudo</c>'s own.
    /// </summary>
    /// <param name="root">The <c>pg_ctl</c> or <c>pg_upgrade</c> process, or the <c>sudo</c> process that runs it.</param>
    /// <param name="cancellationToken">Cancels reading the process table.</param>
    /// <returns>The process IDs, parents before their children.</returns>
    internal static async Task<int[]> FindAsync(int root, CancellationToken cancellationToken)
        => [.. Walk(await ReadAsync(cancellationToken).ConfigureAwait(false), root)];

    /// <summary>
    /// Lists a process's descendants that have not exited, leaving out those running as root.
    /// </summary>
    /// <param name="process">The process, which is not listed.</param>
    /// <param name="cancellationToken">Cancels reading the process table.</param>
    /// <returns>The process IDs, parents before their children.</returns>
    internal static async Task<int[]> FindDescendantsAsync(int process, CancellationToken cancellationToken)
    {
        Dictionary<int, Entry> table = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return [.. Walk(table, process).Where(found => found != process && table[found].State is not ('Z' or 'X'))];
    }

    /// <summary>
    /// Lists a process and its descendants in a process table, parents before their children, leaving out those running
    /// as root.
    /// </summary>
    private static List<int> Walk(Dictionary<int, Entry> table, int root)
    {
        var found = new List<int>();
        if (!table.ContainsKey(root))
        {
            return found;
        }

        ILookup<int, int> children = table.Values.ToLookup(static entry => entry.Parent, static entry => entry.Process);
        var pending = new Queue<int>([root]);
        while (pending.TryDequeue(out int process))
        {
            if (table[process].User != 0)
            {
                found.Add(process);
            }

            foreach (int child in children[process])
            {
                pending.Enqueue(child);
            }
        }

        return found;
    }

    /// <summary>
    /// Waits until each process has stopped or exited, so none of them runs again before it is continued. A process
    /// stopped by a signal is in state T, and one stopped under a debugger in t.
    /// </summary>
    /// <param name="processes">The processes sent <c>SIGSTOP</c>.</param>
    /// <param name="limit">How long they may take to stop.</param>
    /// <returns>A task completing once none of them runs.</returns>
    /// <exception cref="InvalidOperationException">A process still ran when the limit passed.</exception>
    internal static Task WaitUntilStoppedAsync(IReadOnlyCollection<int> processes, TimeSpan limit)
        => WaitForStatesAsync(processes, "TtZX", "stop", limit);

    /// <summary>
    /// Waits until each process has exited.
    /// </summary>
    /// <param name="processes">The processes sent <c>SIGKILL</c>.</param>
    /// <param name="limit">How long they may take to exit.</param>
    /// <returns>A task completing once all of them have exited.</returns>
    /// <exception cref="InvalidOperationException">A process still existed when the limit passed.</exception>
    internal static Task WaitUntilExitedAsync(IReadOnlyCollection<int> processes, TimeSpan limit)
        => WaitForStatesAsync(processes, "ZX", "exit", limit);

    /// <summary>
    /// Waits until each process is gone or in one of the given states. One that has exited but whose parent has not yet
    /// reaped it is in state Z or X.
    /// </summary>
    private static async Task WaitForStatesAsync(IReadOnlyCollection<int> processes, string states, string verb, TimeSpan limit)
    {
        long deadline = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        while (true)
        {
            Dictionary<int, Entry> table = await ReadAsync(CancellationToken.None).ConfigureAwait(false);
            int[] remaining = [.. processes.Where(process => table.TryGetValue(process, out Entry entry) && !states.Contains(entry.State))];
            if (remaining.Length == 0)
            {
                return;
            }

            if (Environment.TickCount64 >= deadline)
            {
                throw new InvalidOperationException(
                    $"Processes {string.Join(", ", remaining)} did not {verb} within {limit.TotalSeconds} seconds.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads every process's ID, parent, effective user and state, from <c>/proc</c> on Linux and from <c>ps</c> on macOS.
    /// </summary>
    private static async Task<Dictionary<int, Entry>> ReadAsync(CancellationToken cancellationToken)
    {
        var table = new Dictionary<int, Entry>();
        if (OperatingSystem.IsLinux())
        {
            foreach (string directory in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out int process))
                {
                    continue;
                }

                string stat;
                string status;
                try
                {
                    stat = await File.ReadAllTextAsync(Path.Join(directory, "stat"), cancellationToken).ConfigureAwait(false);
                    status = await File.ReadAllTextAsync(Path.Join(directory, "status"), cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // The process exited while the table was read.
                    continue;
                }

                // The command name in parentheses can hold spaces and parentheses, so the state and the parent follow
                // the last closing parenthesis.
                string[] fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                string? users = status.Split('\n').FirstOrDefault(static line => line.StartsWith("Uid:", StringComparison.Ordinal));
                if (fields.Length < 2 || users is null)
                {
                    continue;
                }

                // The Uid line lists the real, effective, saved and file-system user IDs.
                long user = long.Parse(users.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries)[2], CultureInfo.InvariantCulture);
                table[process] = new Entry(process, int.Parse(fields[1], CultureInfo.InvariantCulture), user, fields[0][0]);
            }

            return table;
        }

        string[] arguments = ["-A", "-o", "pid=", "-o", "ppid=", "-o", "uid=", "-o", "stat="];
        ProcessResult listing = await ProcessRunner.RunAsync("ps", arguments, new Dictionary<string, string?>(), cancellationToken)
            .ConfigureAwait(false);
        listing.EnsureSuccess("ps", arguments);
        foreach (string line in listing.StandardOutput.Split('\n'))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 4)
            {
                int process = int.Parse(fields[0], CultureInfo.InvariantCulture);
                table[process] = new Entry(process, int.Parse(fields[1], CultureInfo.InvariantCulture),
                    long.Parse(fields[2], CultureInfo.InvariantCulture), fields[3][0]);
            }
        }

        return table;
    }

    /// <summary>
    /// A process table row.
    /// </summary>
    /// <param name="Process">The process ID.</param>
    /// <param name="Parent">The parent's process ID.</param>
    /// <param name="User">The effective user ID.</param>
    /// <param name="State">The state's letter, such as R, S or T.</param>
    private readonly record struct Entry(int Process, int Parent, long User, char State);
}
