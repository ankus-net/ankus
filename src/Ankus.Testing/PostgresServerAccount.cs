using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

/// <summary>
/// Runs PostgreSQL server tools and owns server storage as the current account, or as another Unix account through
/// <c>sudo -u</c>, as <c>cargo pgrx test --runas</c> does.
/// </summary>
internal sealed class PostgresServerAccount
{
    /// <summary>
    /// How long a brief command, such as one that reads a file or sends a signal, may take.
    /// </summary>
    private static readonly TimeSpan s_commandLimit = TimeSpan.FromMinutes(2);

    private PostgresServerAccount(string? name) => Name = name;

    /// <summary>
    /// Gets the account running the test process.
    /// </summary>
    internal static PostgresServerAccount Current { get; } = new(null);

    /// <summary>
    /// Gets the other account's name, or null for the current account.
    /// </summary>
    internal string? Name { get; }

    /// <summary>
    /// Selects the account that owns and runs a test server.
    /// </summary>
    /// <param name="name">A Unix account name, or null for the current account.</param>
    /// <returns>The selected account.</returns>
    /// <exception cref="ArgumentException">The name is blank, begins with a dash or contains a control character.</exception>
    /// <exception cref="PlatformNotSupportedException">Another account is requested on Windows.</exception>
    internal static PostgresServerAccount Create(string? name)
    {
        if (name is null)
        {
            return Current;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.StartsWith('-') || name.Any(char.IsControl) || name.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("The server account must be a Unix account name.", nameof(name));
        }

        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Running the test server as another account is not supported on Windows.");
        }

        return new PostgresServerAccount(name);
    }

    /// <summary>
    /// Runs a PostgreSQL tool as this account, passing the selected environment to it explicitly through
    /// <c>env</c> because <c>sudo</c> resets the environment.
    /// </summary>
    /// <param name="fileName">The executable's absolute path.</param>
    /// <param name="arguments">Individual command-line arguments.</param>
    /// <param name="environment">Environment variables to set; null values are omitted.</param>
    /// <param name="cancellationToken">Cancels and terminates the process.</param>
    /// <param name="captureOutput">Whether to redirect output; otherwise the child inherits the host's handles.</param>
    /// <param name="workingDirectory">
    /// The tool's working directory, or null for the current directory, or <c>/</c> when another account runs it.
    /// </param>
    /// <param name="terminateProcessTree">
    /// Whether cancellation also terminates the tool's descendants. Another account's tool is run by <c>sudo</c>, and
    /// cancellation ends the tool through <c>sudo</c> before <c>sudo</c> itself exits.
    /// </param>
    /// <param name="awaitDescendants">
    /// Whether the result also waits for the processes the tool starts, which hold its output open until they exit. On
    /// Unix they hold it through the tool's standard input, which is then a copy of the output and which
    /// <c>pg_ctl</c> replaces with <c>/dev/null</c> for a server it starts. On Windows they inherit the output itself,
    /// and so do servers.
    /// </param>
    /// <param name="started">
    /// Receives the started process before this returns, for a caller that ends the tool's descendants itself: the tool,
    /// the shell that waits for its descendants, or the <c>sudo</c> process that runs either.
    /// </param>
    /// <param name="ipcNamespace">
    /// Whether the tool runs in a new IPC namespace, which root creates through <c>sudo -n unshare --ipc</c> before
    /// <c>sudo</c> runs the tool as this account, so that a server it starts keeps its System V shared memory apart and
    /// CRIU can checkpoint it. Only Linux has IPC namespaces.
    /// </param>
    /// <returns>The captured process result.</returns>
    /// <remarks>
    /// On Linux and macOS, a tool runs under a shell that stays its parent when the result waits for its descendants, or
    /// when cancellation ends them and no caller receives the started process. Cancellation stops the tool and its
    /// descendants before it kills them, so none starts another in between, and never stops the shell. A stopped child
    /// of the test host stalls .NET on macOS, and <c>sudo</c> stops itself when its own child stops.
    /// </remarks>
    internal Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken, bool captureOutput = true,
        string? workingDirectory = null, bool terminateProcessTree = true, bool awaitDescendants = false,
        Action<Process>? started = null, bool ipcNamespace = false)
    {
        string tool = fileName;
        IReadOnlyList<string> toolArguments = arguments;
        bool held = !OperatingSystem.IsWindows() && (awaitDescendants || (terminateProcessTree && started is null));
        if (held)
        {
            tool = "/bin/sh";
            toolArguments = ["-c", awaitDescendants ? AwaitingScript : HoldingScript, fileName, .. arguments];
        }

        if (Name is null && !ipcNamespace)
        {
            return ProcessRunner.RunAsync(tool, toolArguments, environment, cancellationToken, captureOutput, workingDirectory,
                terminateProcessTree, started, end: held && terminateProcessTree ? EndBelowAsync : null);
        }

        string[] assignments = [.. environment.Where(static pair => pair.Value is not null).Select(static pair => pair.Key + "=" + pair.Value)];
        string[] command = ["env", .. assignments, tool, .. toolArguments];
        if (workingDirectory is not null)
        {
            // sudo starts the tool in the caller's directory, which the account may not reach, so the shell changes to
            // a directory the account owns first.
            command = ["sh", "-c", "cd -- \"$0\" && exec \"$@\"", workingDirectory, .. command];
        }

        // For a new IPC namespace, root creates it and the tool runs in it as this account. Every process between runs as
        // root, so cancellation still finds the tool as the first process below sudo that does not.
        string[] sudoArguments = ipcNamespace
            ? ["-n", "--", "unshare", "--ipc", "--", "sudo", "-n", "-u", Name ?? Environment.UserName, "--", .. command]
            : ["-u", Name!, "--", .. command];
        return ProcessRunner.RunAsync("sudo", sudoArguments,
            new Dictionary<string, string?>(), cancellationToken, captureOutput, workingDirectory: "/", terminateProcessTree: false,
            started: started, end: sudo => EndSudoCommandAsync(sudo, terminateProcessTree));
    }

    /// <summary>
    /// The script of the shell that runs a tool and stays its parent, which a shell would otherwise replace with the
    /// tool. The tool is <c>$0</c>, and its arguments follow.
    /// </summary>
    private const string HoldingScript = "\"$0\" \"$@\"; exit $?";

    /// <summary>
    /// The script of the shell that holds a tool whose descendants hold its output open, which gives the tool a copy of
    /// its output as standard input that the descendants inherit.
    /// </summary>
    private const string AwaitingScript = "\"$0\" \"$@\" 0>&1; exit $?";

    /// <summary>
    /// Runs a PostgreSQL tool as this account and throws a detailed exception when it fails.
    /// </summary>
    /// <param name="fileName">The executable's absolute path.</param>
    /// <param name="arguments">Individual command-line arguments.</param>
    /// <param name="environment">Environment variables to set; null values are omitted for another account.</param>
    /// <param name="cancellationToken">Cancels and terminates the process.</param>
    /// <param name="captureOutput">Whether to redirect output; otherwise the child inherits the host's handles.</param>
    /// <param name="terminateProcessTree">Whether cancellation also terminates the tool's descendants.</param>
    /// <param name="started">Receives the started tool, or the <c>sudo</c> process that runs it, before this returns.</param>
    /// <returns>The successful process result.</returns>
    internal async Task<ProcessResult> RunCheckedAsync(string fileName, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken, bool captureOutput = true,
        bool terminateProcessTree = true, Action<Process>? started = null)
    {
        ProcessResult result = await RunAsync(fileName, arguments, environment, cancellationToken, captureOutput,
            terminateProcessTree: terminateProcessTree, started: started).ConfigureAwait(false);
        result.EnsureSuccess(fileName, arguments);
        return result;
    }

    /// <summary>
    /// Creates a directory and its missing parents owned by this account.
    /// </summary>
    /// <param name="path">The absolute directory path.</param>
    /// <param name="cancellationToken">Cancels creation.</param>
    /// <returns>A task completing after creation.</returns>
    internal async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        if (Name is null)
        {
            Directory.CreateDirectory(path);
            return;
        }

        await RunSudoCheckedAsync(["mkdir", "-p", "--", path], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes UTF-8 text to a file owned by this account, replacing any existing content.
    /// </summary>
    /// <param name="path">The absolute file path.</param>
    /// <param name="contents">The text to write.</param>
    /// <param name="cancellationToken">Cancels writing.</param>
    /// <returns>A task completing after the file is written.</returns>
    internal async Task WriteFileAsync(string path, string contents, CancellationToken cancellationToken)
    {
        if (Name is null)
        {
            await File.WriteAllTextAsync(path, contents, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteThroughSudoAsync(["tee", "--", path], contents, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes UTF-8 text to a new file that only this account can read, as PostgreSQL and libpq require of a private
    /// key on Unix.
    /// </summary>
    /// <param name="path">The absolute path of a file that does not exist yet.</param>
    /// <param name="contents">The text to write.</param>
    /// <param name="cancellationToken">Cancels writing.</param>
    /// <returns>A task completing after the file is written.</returns>
    internal async Task WritePrivateFileAsync(string path, string contents, CancellationToken cancellationToken)
    {
        if (Name is null)
        {
            PrivateFile.Write(path, contents);
            return;
        }

        // The file is created with no access for others, so it is never readable by them, even briefly.
        string[] arguments = ["sh", "-c", "umask 077 && set -C && cat > \"$1\"", "sh", path];
        await WriteThroughSudoAsync(arguments, contents, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a file this account owns. A missing file is already deleted.
    /// </summary>
    /// <param name="path">The absolute file path.</param>
    /// <param name="cancellationToken">Cancels deletion.</param>
    /// <returns>A task completing after deletion.</returns>
    internal async Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        if (Name is null)
        {
            File.Delete(path);
            return;
        }

        await RunSudoCheckedAsync(["rm", "-f", "--", path], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a file that this account owns, or returns an empty string when it does not exist.
    /// </summary>
    /// <param name="path">The absolute file path.</param>
    /// <returns>The file's UTF-8 text.</returns>
    internal string ReadFile(string path)
    {
        if (Name is null)
        {
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        string[] arguments = ["sh", "-c", "if test -e \"$1\"; then exec cat -- \"$1\"; fi", "sh", path];
        using Process process = StartSudo(arguments, redirectInput: false);
        (string text, string error) = CompleteBriefly(process, arguments);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sudo -u {Name} could not read '{path}' (exit {process.ExitCode}): {error}");
        }

        return text;
    }

    /// <summary>
    /// Copies a stopped server's data directory, or a backup of one, to a new directory this account owns, keeping each
    /// file's permissions, which PostgreSQL checks on Unix.
    /// </summary>
    /// <remarks>
    /// A <c>pg_wal</c> that links to a write-ahead log kept apart, as <c>initdb --waldir</c> makes it, is copied as the
    /// log it links to. Given a directory for the log, the copy keeps it there and links <c>pg_wal</c> to it, with a
    /// symbolic link on Unix and a junction on Windows, as <c>initdb</c> does.
    /// </remarks>
    /// <param name="source">The directory to copy.</param>
    /// <param name="destination">The new directory, which must not exist.</param>
    /// <param name="walDestination">
    /// The new directory that holds the copy's write-ahead log, which must not exist and whose parent must, or null to
    /// keep the log in the copy's <c>pg_wal</c>.
    /// </param>
    /// <param name="cancellationToken">Cancels copying.</param>
    /// <returns>A task completing after the copy.</returns>
    /// <exception cref="NotSupportedException">
    /// The directory contains a symbolic link or junction other than <c>pg_wal</c>, such as a tablespace's, whose target
    /// a copy would share.
    /// </exception>
    internal async Task CopyDirectoryAsync(string source, string destination, string? walDestination, CancellationToken cancellationToken)
    {
        if (Name is null)
        {
            // A directory that is no data directory, such as the client certificates', has no pg_wal.
            var wal = new DirectoryInfo(Path.Join(source, "pg_wal"));
            DirectoryInfo? walSource = !wal.Exists ? null : wal.LinkTarget is null ? wal : wal.ResolveLinkTarget(returnFinalTarget: true) as DirectoryInfo;
            CopyTree(new DirectoryInfo(source), destination, skipped: "pg_wal", cancellationToken);
            if (walSource is null)
            {
                return;
            }

            CopyTree(walSource, walDestination ?? Path.Join(destination, "pg_wal"), skipped: null, cancellationToken);
            if (walDestination is not null)
            {
                await CreateDirectoryLinkAsync(Path.Join(destination, "pg_wal"), walDestination, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // cp -R copies a link as a link, so a linked pg_wal is copied again through it. A trailing slash makes cp copy
        // what the link names.
        const string Script = """
            set -e
            link=$(find "$1" -path "$1/pg_wal" -prune -o -type l -print | head -n 1)
            if [ -n "$link" ]; then printf '%s\n' "$link"; exit 3; fi
            cp -R -p -- "$1" "$2"
            if [ -L "$2/pg_wal" ]; then rm -- "$2/pg_wal"; cp -R -p -- "$1/pg_wal/" "$2/pg_wal"; fi
            if [ -n "$3" ]; then mv -- "$2/pg_wal" "$3"; ln -s -- "$3" "$2/pg_wal"; fi
            """;
        string[] arguments = ["/bin/sh", "-c", Script, "sh", source, destination, walDestination ?? string.Empty];
        ProcessResult copied = await RunSudoAsync(arguments, cancellationToken).ConfigureAwait(false);
        if (copied.ExitCode == 3)
        {
            throw CreateLinkError(copied.StandardOutput.TrimEnd('\n'));
        }

        copied.EnsureSuccess("sudo", ["-u", Name, "--", .. arguments]);
    }

    /// <summary>
    /// Links a new directory entry to a directory for the current account: a symbolic link on Unix, and on Windows a
    /// junction, which PostgreSQL makes and which needs no privilege.
    /// </summary>
    private static async Task CreateDirectoryLinkAsync(string link, string target, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // .NET creates symbolic links, which need a privilege on Windows, and cmd's mklink also creates junctions.
        string[] arguments = ["/d", "/c", "mklink", "/J", link, target];
        ProcessResult made = await ProcessRunner.RunAsync("cmd.exe", arguments, new Dictionary<string, string?>(), cancellationToken)
            .ConfigureAwait(false);
        made.EnsureSuccess("cmd.exe", arguments);
    }

    /// <summary>
    /// Lists the files beneath a directory this account owns, in ordinal order.
    /// </summary>
    /// <param name="directory">The directory to list. A missing directory has no files.</param>
    /// <param name="cancellationToken">Cancels listing.</param>
    /// <returns>The files' absolute paths.</returns>
    internal async Task<IReadOnlyList<string>> ListFilesAsync(string directory, CancellationToken cancellationToken)
    {
        if (Name is null)
        {
            return Directory.Exists(directory)
                ? [.. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)]
                : [];
        }

        string[] arguments = ["sh", "-c", "if test -d \"$1\"; then exec find \"$1\" -type f; fi", "sh", directory];
        ProcessResult result = await RunSudoAsync(arguments, cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess("sudo", ["-u", Name, "--", .. arguments]);
        return [.. result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)];
    }

    internal static NotSupportedException CreateLinkError(string link)
        => new($"'{link}' is a link, such as a tablespace's, which a copy of the data directory would share with the original.");

    /// <summary>
    /// Copies a directory tree for the current account, keeping Unix permissions and refusing links.
    /// </summary>
    /// <param name="source">The directory to copy.</param>
    /// <param name="destination">The new directory.</param>
    /// <param name="skipped">The name of an entry directly in the source to leave out, or null.</param>
    /// <param name="cancellationToken">Cancels copying.</param>
    private static void CopyTree(DirectoryInfo source, string destination, string? skipped, CancellationToken cancellationToken)
    {
        if (source.LinkTarget is not null)
        {
            throw CreateLinkError(source.FullName);
        }

        Directory.CreateDirectory(destination);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, source.UnixFileMode);
        }

        foreach (FileSystemInfo entry in source.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Name == skipped)
            {
                continue;
            }

            string target = Path.Join(destination, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                CopyTree(directory, target, skipped: null, cancellationToken);
                continue;
            }

            if (entry.LinkTarget is not null)
            {
                throw CreateLinkError(entry.FullName);
            }

            File.Copy(entry.FullName, target);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(target, entry.UnixFileMode);
            }
        }
    }

    /// <summary>
    /// Tells whether a file or directory exists, in a directory that only this account may be able to search.
    /// </summary>
    /// <param name="path">The absolute path.</param>
    /// <returns>Whether the path exists.</returns>
    internal bool Exists(string path)
    {
        if (Name is null)
        {
            return Path.Exists(path);
        }

        string[] arguments = ["sh", "-c", "if test -e \"$1\"; then echo yes; fi", "sh", path];
        using Process process = StartSudo(arguments, redirectInput: false);
        (string text, string error) = CompleteBriefly(process, arguments);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sudo -u {Name} could not check '{path}' (exit {process.ExitCode}): {error}");
        }

        return text.Trim() == "yes";
    }

    /// <summary>
    /// Sends a signal to processes running as this account.
    /// </summary>
    /// <remarks>
    /// <c>kill</c> goes on past a process that has exited and reports it in its exit status, so the caller checks the
    /// processes' state itself.
    /// </remarks>
    /// <param name="signal">The signal's name without its <c>SIG</c> prefix, such as <c>STOP</c>.</param>
    /// <param name="processes">The process IDs.</param>
    /// <returns>A task completing once the signals are sent.</returns>
    /// <exception cref="InvalidOperationException"><c>kill</c> had not finished within two minutes.</exception>
    internal async Task SignalAsync(string signal, IReadOnlyCollection<int> processes)
    {
        string[] arguments =
        [
            "-c", "kill -s \"$0\" \"$@\"", signal, .. processes.Select(static process => process.ToString(CultureInfo.InvariantCulture)),
        ];
        using var limit = new CancellationTokenSource(s_commandLimit);
        try
        {
            // kill returns at once, so a stalled one is ended with sudo alone, which sends no further signal.
            await (Name is null
                ? ProcessRunner.RunAsync("/bin/sh", arguments, new Dictionary<string, string?>(), limit.Token)
                : ProcessRunner.RunAsync("sudo", ["-u", Name, "--", "/bin/sh", .. arguments], new Dictionary<string, string?>(),
                    limit.Token, workingDirectory: "/", terminateProcessTree: false)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new InvalidOperationException($"kill -s {signal} did not finish within {s_commandLimit.TotalSeconds} seconds.");
        }
    }

    /// <summary>
    /// Deletes a directory tree that belonged to a stopped server.
    /// </summary>
    /// <param name="path">The absolute directory path. A missing directory is already deleted.</param>
    internal void DeleteDirectory(string path)
    {
        if (Name is null)
        {
            Ankus.PgConfig.PostgresServerStorage.Delete(path);
            return;
        }

        string[] arguments = ["rm", "-rf", "--", path];
        using Process process = StartSudo(arguments, redirectInput: false);
        (_, string error) = CompleteBriefly(process, arguments);
        if (process.ExitCode != 0)
        {
            throw new IOException($"sudo -u {Name} could not delete '{path}' (exit {process.ExitCode}): {error}");
        }
    }

    private async Task RunSudoCheckedAsync(string[] arguments, CancellationToken cancellationToken)
    {
        using Process process = StartSudo(arguments, redirectInput: false);
        await CompleteAsync(process, arguments, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a command as this account through <c>sudo</c>, and ends the command itself when the run is canceled.
    /// </summary>
    private Task<ProcessResult> RunSudoAsync(string[] arguments, CancellationToken cancellationToken)
        => ProcessRunner.RunAsync("sudo", ["-u", Name!, "--", .. arguments], new Dictionary<string, string?>(), cancellationToken,
            workingDirectory: "/", terminateProcessTree: false, end: sudo => EndSudoCommandAsync(sudo, entireTree: true));

    /// <summary>
    /// Writes text to the standard input of a command that <c>sudo</c> runs as this account, and waits for it.
    /// </summary>
    /// <param name="arguments">The command, which reads the text.</param>
    /// <param name="contents">The text.</param>
    /// <param name="cancellationToken">Cancels writing and ends the command.</param>
    /// <returns>A task completing once the command has succeeded.</returns>
    private async Task WriteThroughSudoAsync(string[] arguments, string contents, CancellationToken cancellationToken)
    {
        using Process process = StartSudo(arguments, redirectInput: true);
        try
        {
            await using StreamWriter input = process.StandardInput;
            await input.WriteAsync(contents.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await EndSudoCommandAsync(process, entireTree: true).ConfigureAwait(false);
            throw;
        }

        await CompleteAsync(process, arguments, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a command that <c>sudo</c> runs as this account, and waits for <c>sudo</c> to exit.
    /// </summary>
    /// <remarks>
    /// <c>sudo</c> cannot relay <c>SIGKILL</c>, so killing it would leave its command running as another account, where
    /// it could write again to a directory that has been deleted. The command is killed through <c>sudo</c> instead, as
    /// often as it takes until <c>sudo</c> exits, which also ends a command that <c>sudo</c> starts after the first kill.
    /// A process that the command starts after the process table is read and before the kill would outlive it, and hold
    /// the command's output open, as the process that <c>pg_basebackup</c> starts to stream the log does. So the
    /// command's descendants are stopped first, and the command runs under a shell that holds it, as
    /// <see cref="RunAsync"/> describes.
    /// </remarks>
    /// <param name="sudo">The running <c>sudo</c> process.</param>
    /// <param name="entireTree">Whether to kill the command's descendants too, or only the command.</param>
    /// <returns>A task completing once <c>sudo</c> has exited.</returns>
    /// <exception cref="InvalidOperationException"><c>sudo</c> had not exited within two minutes.</exception>
    private async Task EndSudoCommandAsync(Process sudo, bool entireTree)
    {
        using var limit = new CancellationTokenSource(s_commandLimit);
        var stopped = new HashSet<int>();
        try
        {
            while (!sudo.HasExited)
            {
                int[] command = entireTree
                    ? await ServerProcessTree.FindDescendantsAsync(sudo.Id, limit.Token).ConfigureAwait(false)
                    : await ServerProcessTree.FindCommandAsync(sudo.Id, limit.Token).ConfigureAwait(false);
                // sudo would stop itself with the process it runs, which is listed first and so never stopped.
                if (entireTree && await StopAsync(command.Skip(1), stopped).ConfigureAwait(false))
                {
                    continue;
                }

                if (command.Length > 0)
                {
                    await SignalAsync("KILL", command).ConfigureAwait(false);
                }

                await Task.WhenAny(sudo.WaitForExitAsync(limit.Token), Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token))
                    .ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            sudo.Kill(entireProcessTree: false);
            throw new InvalidOperationException(
                $"sudo did not exit within {s_commandLimit.TotalSeconds} seconds of its command being ended.");
        }
    }

    /// <summary>
    /// Ends the processes below the shell that holds a tool of this account, and waits for the shell to exit.
    /// </summary>
    /// <remarks>
    /// The tool and its descendants are stopped, along with each process the next reading of the process table finds,
    /// and killed once a reading finds no process that has not stopped. The shell exits once the tool has.
    /// </remarks>
    /// <param name="shell">The shell, which this process started.</param>
    /// <returns>A task completing once the shell has exited.</returns>
    /// <exception cref="InvalidOperationException">The shell had not exited within two minutes.</exception>
    private async Task EndBelowAsync(Process shell)
    {
        using var limit = new CancellationTokenSource(s_commandLimit);
        var stopped = new HashSet<int>();
        try
        {
            while (!shell.HasExited)
            {
                int[] below = await ServerProcessTree.FindDescendantsAsync(shell.Id, limit.Token).ConfigureAwait(false);
                if (await StopAsync(below, stopped).ConfigureAwait(false))
                {
                    continue;
                }

                if (below.Length > 0)
                {
                    await SignalAsync("KILL", below).ConfigureAwait(false);
                }

                await Task.WhenAny(shell.WaitForExitAsync(limit.Token), Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token))
                    .ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            shell.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"The shell did not exit within {s_commandLimit.TotalSeconds} seconds of its tool being ended.");
        }
    }

    /// <summary>
    /// Stops the processes that were not stopped before, and waits until they have.
    /// </summary>
    /// <remarks>
    /// A process that has stopped starts no other, and any process it started before then appears in the next reading of
    /// the process table, so the processes are killed only once a reading finds none to stop. A process that had not yet
    /// stopped could still finish starting a child after the signal, so this waits until it has.
    /// </remarks>
    /// <param name="processes">The processes listed.</param>
    /// <param name="stopped">The processes stopped before, which receives those stopped now.</param>
    /// <returns>Whether any process was stopped now.</returns>
    private async Task<bool> StopAsync(IEnumerable<int> processes, HashSet<int> stopped)
    {
        int[] running = [.. processes.Where(process => !stopped.Contains(process))];
        if (running.Length == 0)
        {
            return false;
        }

        await SignalAsync("STOP", running).ConfigureAwait(false);
        try
        {
            await ServerProcessTree.WaitUntilStoppedAsync(running, s_commandLimit).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // A process that has not stopped, such as one waiting on a disk, is killed with the rest.
        }

        stopped.UnionWith(running);
        return true;
    }

    /// <summary>
    /// Waits for a brief <c>sudo</c> command and reads its output, ending the command once two minutes pass.
    /// </summary>
    /// <param name="process">The running <c>sudo</c> process, whose output is redirected.</param>
    /// <param name="arguments">The command that <c>sudo</c> runs, for the error message.</param>
    /// <returns>The command's standard output and standard error.</returns>
    /// <exception cref="InvalidOperationException">The command had not finished when the limit passed.</exception>
    private (string Output, string Error) CompleteBriefly(Process process, string[] arguments)
    {
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(s_commandLimit) || !Task.WaitAll([output, error], s_commandLimit))
        {
            EndSudoCommandAsync(process, entireTree: true).GetAwaiter().GetResult();
            throw new InvalidOperationException(
                $"sudo -u {Name} {string.Join(' ', arguments)} did not finish within {s_commandLimit.TotalSeconds} seconds.");
        }

        return (output.Result, error.Result);
    }

    private Process StartSudo(string[] arguments, bool redirectInput)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("sudo")
            {
                UseShellExecute = false,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = "/",
            },
        };
        string[] command = ["-u", Name!, "--", .. arguments];
        foreach (string argument in command)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.Start();
        return process;
    }

    private async Task CompleteAsync(Process process, string[] arguments, CancellationToken cancellationToken)
    {
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await EndSudoCommandAsync(process, entireTree: true).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(output, error).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"sudo -u {Name} {string.Join(' ', arguments)} failed (exit {process.ExitCode}): {await error.ConfigureAwait(false)}");
        }
    }
}
