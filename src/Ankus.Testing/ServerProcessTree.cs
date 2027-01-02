using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// Reads the process table on Linux and macOS to find the server that a <c>pg_ctl start</c> runs, the processes of
/// <c>pg_upgrade</c> or the command that <c>sudo</c> runs, and to tell when they have stopped.
/// </summary>
internal static class ServerProcessTree
{
    /// <summary>
    /// Lists the processes that <c>pg_ctl</c>, or the shell that runs <c>pg_upgrade</c>, has started, waiting until it
    /// has started one or has exited. That process and <c>sudo</c>, which this process started, are left out.
    /// </summary>
    /// <remarks>
    /// On macOS, <c>waitid</c> reports a stopped child as waitable even when asked only for children that have exited,
    /// and .NET 10 then checks that child again and again without reaping any other. A stopped child of the test host
    /// therefore stalls every process it runs, so only processes below <c>pg_ctl</c> or the shell are ever stopped.
    /// </remarks>
    /// <param name="root">The <c>pg_ctl</c> process or the shell, or the <c>sudo</c> process that runs it.</param>
    /// <param name="limit">How long it may take to start a process.</param>
    /// <returns>The process IDs, parents before their children, or none once it has exited.</returns>
    /// <exception cref="InvalidOperationException">It had not started a process when the limit passed.</exception>
    internal static async Task<int[]> FindServerAsync(int root, TimeSpan limit)
    {
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            while (true)
            {
                Dictionary<int, Entry> table = await ReadAsync(timeout.Token).ConfigureAwait(false);
                // PostgreSQL refuses to run as root, so the first process below sudo's own that runs as another user is
                // pg_ctl or the shell, and the processes below it are the server's or pg_upgrade's.
                List<int> tree = Walk(table, root);
                if (tree.Count == 0 || HasExited(table[tree[0]]))
                {
                    return [];
                }

                int[] server = [.. tree.Skip(1).Where(process => !HasExited(table[process]))];
                if (server.Length > 0)
                {
                    return server;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException($"pg_ctl process {root} did not start the postmaster within {limit.TotalSeconds} seconds.");
        }
    }

    /// <summary>
    /// Lists a process's descendants that have not exited, leaving out those running as root.
    /// </summary>
    /// <param name="process">The process, which is not listed.</param>
    /// <param name="cancellationToken">Cancels reading the process table.</param>
    /// <returns>The process IDs, parents before their children.</returns>
    internal static async Task<int[]> FindDescendantsAsync(int process, CancellationToken cancellationToken)
    {
        Dictionary<int, Entry> table = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return [.. Walk(table, process).Where(found => found != process && !HasExited(table[found]))];
    }

    /// <summary>
    /// Lists a process's descendants that have not exited, including those running as root.
    /// </summary>
    /// <param name="process">The process, which is not listed.</param>
    /// <param name="cancellationToken">Cancels reading the process table.</param>
    /// <returns>The process IDs, parents before their children.</returns>
    internal static async Task<int[]> FindAllDescendantsAsync(int process, CancellationToken cancellationToken)
    {
        Dictionary<int, Entry> table = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return [.. Walk(table, process, includeRoot: true).Where(found => found != process && !HasExited(table[found]))];
    }

    /// <summary>
    /// Finds the command that <c>sudo</c> runs, which is the first process below it that does not run as root.
    /// </summary>
    /// <param name="sudo">The <c>sudo</c> process.</param>
    /// <param name="cancellationToken">Cancels reading the process table.</param>
    /// <returns>The command's process ID, or none before <c>sudo</c> has started it or once it has exited.</returns>
    internal static async Task<int[]> FindCommandAsync(int sudo, CancellationToken cancellationToken)
    {
        Dictionary<int, Entry> table = await ReadAsync(cancellationToken).ConfigureAwait(false);
        List<int> tree = Walk(table, sudo);
        return tree.Count == 0 || HasExited(table[tree[0]]) ? [] : [tree[0]];
    }

    /// <summary>
    /// Lists a process and its descendants in a process table, parents before their children, leaving out those running
    /// as root unless asked.
    /// </summary>
    private static List<int> Walk(Dictionary<int, Entry> table, int root, bool includeRoot = false)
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
            if (includeRoot || table[process].User != 0)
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
    /// Tells whether a process has exited and waits for its parent to reap it, which leaves it in state Z or X.
    /// </summary>
    private static bool HasExited(Entry entry) => entry.State is 'Z' or 'X';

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
        using var timeout = new CancellationTokenSource(limit);
        int[] remaining = [.. processes];
        try
        {
            while (true)
            {
                Dictionary<int, Entry> table = await ReadAsync(timeout.Token).ConfigureAwait(false);
                remaining = [.. processes.Where(process => table.TryGetValue(process, out Entry entry) && !states.Contains(entry.State))];
                if (remaining.Length == 0)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Processes {string.Join(", ", remaining)} did not {verb} within {limit.TotalSeconds} seconds.");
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
