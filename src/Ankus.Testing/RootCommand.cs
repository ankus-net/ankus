using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// Runs commands as root through passwordless <c>sudo</c>, which CRIU and the IPC namespace of a checkpointable
/// cluster's server need.
/// </summary>
internal static class RootCommand
{
    private static readonly TimeSpan s_endLimit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Runs a command as root. Cancellation kills the command and every process below it.
    /// </summary>
    /// <param name="command">The command and its arguments.</param>
    /// <param name="cancellationToken">Cancels and kills the command.</param>
    /// <param name="started">Receives the <c>sudo</c> process before this returns.</param>
    /// <returns>The captured process result.</returns>
    internal static Task<ProcessResult> RunAsync(IReadOnlyList<string> command, CancellationToken cancellationToken,
        Action<Process>? started = null)
        => ProcessRunner.RunAsync("sudo", ["-n", "--", .. command], new Dictionary<string, string?>(), cancellationToken,
            workingDirectory: "/", terminateProcessTree: false, started: started, end: EndAsync);

    /// <summary>
    /// Runs a command as root and checks that it succeeds.
    /// </summary>
    /// <param name="command">The command and its arguments.</param>
    /// <param name="cancellationToken">Cancels and kills the command.</param>
    /// <returns>The captured process result.</returns>
    /// <exception cref="InvalidOperationException">The command failed.</exception>
    internal static async Task<ProcessResult> RunCheckedAsync(IReadOnlyList<string> command, CancellationToken cancellationToken)
    {
        ProcessResult result = await RunAsync(command, cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess("sudo", ["-n", "--", .. command]);
        return result;
    }

    /// <summary>
    /// Kills processes as root, ignoring those that have already exited.
    /// </summary>
    /// <param name="processes">The process IDs.</param>
    /// <returns>A task completing once the signal is sent.</returns>
    internal static async Task KillAsync(IEnumerable<int> processes)
    {
        string[] ids = [.. processes.Select(static process => process.ToString(CultureInfo.InvariantCulture))];
        if (ids.Length == 0)
        {
            return;
        }

        using var limit = new CancellationTokenSource(s_endLimit);
        _ = await ProcessRunner.RunAsync("sudo", ["-n", "--", "kill", "-KILL", "--", .. ids], new Dictionary<string, string?>(),
            limit.Token, workingDirectory: "/").ConfigureAwait(false);
    }

    /// <summary>
    /// Kills every process below <c>sudo</c> until <c>sudo</c> exits, since it relays no <c>SIGKILL</c> and runs as root.
    /// </summary>
    private static async Task EndAsync(Process sudo)
    {
        using var limit = new CancellationTokenSource(s_endLimit);
        try
        {
            while (!sudo.HasExited)
            {
                await KillAsync(await ServerProcessTree.FindAllDescendantsAsync(sudo.Id, limit.Token).ConfigureAwait(false)).ConfigureAwait(false);
                await Task.WhenAny(sudo.WaitForExitAsync(limit.Token), Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token))
                    .ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new InvalidOperationException($"sudo did not exit within {s_endLimit.TotalSeconds} seconds of its command being killed.");
        }
    }
}
