using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.PgConfig;

/// <summary>
/// Runs Git for the migration fragment checks.
/// </summary>
internal static class MigrationGit
{
    /// <summary>
    /// Runs Git in a directory and captures its standard output.
    /// </summary>
    /// <param name="directory">The directory Git runs in.</param>
    /// <param name="arguments">Git's arguments.</param>
    /// <param name="token">Cancels Git.</param>
    /// <returns>Git's exit code and standard output.</returns>
    internal static async Task<(int Code, byte[] Output)> RunAsync(string directory, IReadOnlyList<string> arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(directory);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Git could not be started.");
        using var output = new MemoryStream();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(output, token);
        Task<string> errors = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        await copy.ConfigureAwait(false);
        _ = await errors.ConfigureAwait(false);
        return (process.ExitCode, output.ToArray());
    }
}
