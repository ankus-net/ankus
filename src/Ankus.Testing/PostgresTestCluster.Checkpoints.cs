using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.Testing;

public sealed partial class PostgresTestCluster
{
    /// <summary>
    /// The action script that CRIU runs at each step of a dump or restore. The <c>ANKUS_</c> variables in CRIU's
    /// environment name the data directory, its copy and a gate that tests hold a step on.
    /// </summary>
    /// <remarks>
    /// After a dump, CRIU holds the server's processes stopped until the script exits, so the copy of the data
    /// directory matches their memory. <c>cp -R</c> copies a link as a link, so a <c>pg_wal</c> that links to a log
    /// kept apart is copied again through it, and any other link, such as a tablespace's, is refused.
    /// </remarks>
    private const string CheckpointScript = """
        #!/bin/sh
        set -e
        case "$CRTOOLS_SCRIPT_ACTION" in
        post-dump)
            if [ -n "$ANKUS_GATE" ]; then cat -- "$ANKUS_GATE" > /dev/null; fi
            link=$(find "$ANKUS_DATA" -path "$ANKUS_DATA/pg_wal" -prune -o -type l -print | head -n 1)
            if [ -n "$link" ]; then printf 'ankus-link: %s\n' "$link" >&2; exit 3; fi
            cp -R -p -- "$ANKUS_DATA" "$ANKUS_COPY"
            if [ -L "$ANKUS_COPY/pg_wal" ]; then
                rm -- "$ANKUS_COPY/pg_wal"
                cp -R -p -- "$ANKUS_DATA/pg_wal/" "$ANKUS_COPY/pg_wal"
            fi
            ;;
        post-restore)
            if [ -n "$ANKUS_GATE" ]; then cat -- "$ANKUS_GATE" > /dev/null; fi
            ;;
        esac
        """;

    /// <summary>
    /// Kills every process in the IPC namespace of the postmaster that <c>postmaster.pid</c> names, once that process
    /// runs in the data directory and in a namespace other than root's, and waits until none remains.
    /// </summary>
    private const string KillNamespaceScript = """
        pm=$1
        data=$(realpath -- "$2")
        [ "$(readlink "/proc/$pm/cwd" 2>/dev/null)" = "$data" ] || exit 0
        ns=$(readlink "/proc/$pm/ns/ipc" 2>/dev/null) || exit 0
        [ "$ns" != "$(readlink /proc/self/ns/ipc)" ] || exit 0
        while :; do
            found=
            for p in /proc/[0-9]*; do
                if [ "$(readlink "$p/ns/ipc" 2>/dev/null)" = "$ns" ]; then found="$found ${p#/proc/}"; fi
            done
            [ -n "$found" ] || exit 0
            kill -KILL $found 2>/dev/null || true
            sleep 0.05
        done
        """;

    /// <summary>
    /// Puts a reverted data directory and write-ahead log in place of the cluster's, as its own account.
    /// </summary>
    private const string SwapScript = """
        set -e
        rm -rf -- "$1"
        mv -- "$2" "$1"
        if [ -n "$3" ]; then
            rm -rf -- "$3"
            mv -- "$4" "$3"
            rm -- "$1/pg_wal"
            ln -s -- "$3" "$1/pg_wal"
        fi
        """;

    private int _checkpoints;

    /// <summary>
    /// Checkpoints the running server with CRIU: its processes with their memory, and a copy of the data directory
    /// and write-ahead log as they were at that moment. The server goes on running, and its connections stay open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cluster must start with <see cref="PostgresTestClusterOptions.Checkpointable"/>, and CRIU runs as root through
    /// passwordless <c>sudo</c>. CRIU stops the server's processes, saves them, and lets them run again once the data
    /// directory is copied, which keeps both at the same point. It closes no connection, and a revert restores the
    /// server's connections as closed.
    /// </para>
    /// <para>
    /// The checkpoint takes up to <see cref="PostgresTestClusterOptions.ShutdownTimeout"/>. Killing CRIU partway would
    /// leave the server's processes stopped or changed, so once the checkpoint is canceled or runs out of time, CRIU may
    /// finish within another <see cref="PostgresTestClusterOptions.ShutdownTimeout"/> before it is killed. Either way the
    /// checkpoint's files are deleted.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Cancels the checkpoint.</param>
    /// <returns>The checkpoint, owned by the caller.</returns>
    /// <exception cref="PlatformNotSupportedException">The platform is not Linux.</exception>
    /// <exception cref="InvalidOperationException">
    /// The cluster is not checkpointable, its server is not running, another stop or start has not finished, or CRIU
    /// failed or did not finish in time.
    /// </exception>
    /// <exception cref="NotSupportedException">The data directory holds a link, such as a tablespace's.</exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task<PostgresTestProcessCheckpoint> CheckpointAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw CreateCheckpointPlatformError();
        }

        RequireCheckpointable();
        TaskCompletionSource transition = BeginTransition();
        try
        {
            if (!await IsRunningAsync(cancellationToken).ConfigureAwait(false) || ReadPostmasterIdentity() is not { } identity)
            {
                throw new InvalidOperationException("The cluster's server is not running.");
            }

            string directory = DataDirectory + ".checkpoint-" + Interlocked.Increment(ref _checkpoints).ToString(CultureInfo.InvariantCulture);
            string images = Path.Join(directory, "images");
            using var budget = new CancellationTokenSource(_options.ShutdownTimeout, _options.TimeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            PostgresTestProcessCheckpoint? checkpoint = null;
            try
            {
                await _account.CreateDirectoryAsync(images, timeout.Token).ConfigureAwait(false);
                string[] command =
                [
                    "criu", "dump", "--tree", identity.Process.ToString(CultureInfo.InvariantCulture), "--images-dir", images,
                    "--leave-running", "--tcp-close",
                ];
                ProcessResult dumped = await RunCriuAsync(command, Path.Join(directory, "data"), _options.CheckpointGate, "checkpoint",
                    timeout.Token).ConfigureAwait(false);
                const string LinkMarker = "ankus-link: ";
                int link = dumped.StandardError.IndexOf(LinkMarker, StringComparison.Ordinal);
                if (link >= 0)
                {
                    link += LinkMarker.Length;
                    throw PostgresServerAccount.CreateLinkError(dumped.StandardError[link..dumped.StandardError.IndexOf('\n', link)]);
                }

                dumped.EnsureSuccess(command[0], command[1..]);
                checkpoint = new PostgresTestProcessCheckpoint(this, directory, (int)identity.Process, identity.StartTime);
                return checkpoint;
            }
            catch (OperationCanceledException error) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw CreateCheckpointTimeout(error);
            }
            catch (InvalidOperationException error) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw CreateCheckpointTimeout(error);
            }
            finally
            {
                if (checkpoint is null)
                {
                    await DeleteCheckpointDirectoryAsync(directory).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Reverts the cluster to a checkpoint: the server's processes with their memory, under the same postmaster start,
    /// and the data directory and write-ahead log as they were. What the server wrote after the checkpoint is gone, and
    /// connections made before the revert are closed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The checkpoint's data directory is copied beside the cluster's first. Then every process of the running server,
    /// which has its IPC namespace to itself, is killed, the copy takes the data directory's place, and CRIU restores
    /// the processes with their process IDs and their namespace's shared memory. Their connections come back closed, so
    /// each server process exits the next time it reads from its client. A stopped cluster can revert as well, and a
    /// checkpoint can be reverted to again.
    /// </para>
    /// <para>
    /// The revert takes up to <see cref="PostgresTestClusterOptions.StartupTimeout"/>. Canceled or out of time while
    /// the copy is made, it deletes the copy and leaves the server as it was. Once the server has been killed, it leaves
    /// the cluster stopped with the checkpoint's files, which start as after a crash, and a CRIU restore that is running
    /// may finish within <see cref="PostgresTestClusterOptions.ShutdownTimeout"/>, after which the restored server is
    /// killed again; CRIU itself is killed with what it restored once that time passes.
    /// </para>
    /// </remarks>
    /// <param name="checkpoint">A checkpoint of this cluster.</param>
    /// <param name="cancellationToken">Cancels the revert.</param>
    /// <returns>A task completing once the restored server runs.</returns>
    /// <exception cref="ArgumentException">The checkpoint belongs to another cluster.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform is not Linux.</exception>
    /// <exception cref="InvalidOperationException">
    /// The cluster is not checkpointable, another stop or start has not finished, or CRIU failed or did not finish in
    /// time. A failed restore leaves the cluster stopped with the checkpoint's files.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The cluster or the checkpoint is disposed.</exception>
    public async Task RevertAsync(PostgresTestProcessCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (!OperatingSystem.IsLinux())
        {
            throw CreateCheckpointPlatformError();
        }

        RequireCheckpointable();
        if (!ReferenceEquals(checkpoint.Cluster, this))
        {
            throw new ArgumentException("The checkpoint belongs to another cluster.", nameof(checkpoint));
        }

        ObjectDisposedException.ThrowIf(checkpoint.IsDisposed, checkpoint);
        TaskCompletionSource transition = BeginTransition();
        try
        {
            using var budget = new CancellationTokenSource(_options.StartupTimeout, _options.TimeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            try
            {
                await RevertCoreAsync(checkpoint, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw CreateRevertTimeout(error);
            }
            catch (InvalidOperationException error) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw CreateRevertTimeout(error);
            }
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Deletes a checkpoint's directory, whose images CRIU wrote as root.
    /// </summary>
    /// <param name="directory">The checkpoint's directory.</param>
    /// <returns>A task completing after deletion.</returns>
    internal static async Task DeleteCheckpointDirectoryAsync(string directory)
    {
        using var limit = new CancellationTokenSource(s_statusTimeout);
        _ = await RootCommand.RunCheckedAsync(["rm", "-rf", "--", directory], limit.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks that checkpoints can run here: on Linux, with CRIU that root runs through passwordless <c>sudo</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>A task completing once the check passes.</returns>
    /// <exception cref="PlatformNotSupportedException">The platform is not Linux.</exception>
    /// <exception cref="InvalidOperationException"><c>sudo -n criu check</c> failed.</exception>
    private static async Task RequireCheckpointsAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw CreateCheckpointPlatformError();
        }

        // criu check tests the kernel features that a dump and restore use, which an unprivileged container lacks even
        // where its root runs criu.
        ProcessResult check;
        try
        {
            check = await RootCommand.RunAsync(["criu", "check"], cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Checkpoints run CRIU as root through sudo, which is not installed.", error);
        }

        if (check.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "Checkpoints run CRIU and unshare as root through passwordless sudo, and 'sudo -n criu check' failed: " +
                (check.StandardOutput + check.StandardError).Trim());
        }
    }

    private static PlatformNotSupportedException CreateCheckpointPlatformError()
        => new("Checkpoints need CRIU and IPC namespaces, which only Linux has.");

    /// <summary>
    /// Throws unless the cluster can be checkpointed.
    /// </summary>
    private void RequireCheckpointable()
    {
        ThrowIfDisposed();
        if (!_options.Checkpointable)
        {
            throw new InvalidOperationException("Start the cluster with Checkpointable to checkpoint its server.");
        }
    }

    private InvalidOperationException CreateCheckpointTimeout(Exception error)
        => new($"The checkpoint exceeded ShutdownTimeout ({_options.ShutdownTimeout}).", error);

    private InvalidOperationException CreateRevertTimeout(Exception error)
        => new($"The revert exceeded StartupTimeout ({_options.StartupTimeout}).\nLog: {LogFilePath}\n{ReadServerLog()}", error);

    /// <summary>
    /// Copies the checkpoint's files beside the cluster's, kills the server, puts the copy in place and restores the
    /// checkpoint's processes.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private async Task RevertCoreAsync(PostgresTestProcessCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        string staging = DataDirectory + ".revert";
        string? walStaging = WalDirectory is null ? null : WalDirectory + ".revert";
        bool copied = false;
        try
        {
            await _account.CopyDirectoryAsync(Path.Join(checkpoint.Directory, "data"), staging, walStaging, cancellationToken)
                .ConfigureAwait(false);
            copied = true;
        }
        finally
        {
            if (!copied)
            {
                _account.DeleteDirectory(staging);
                if (walStaging is not null)
                {
                    _account.DeleteDirectory(walStaging);
                }
            }
        }

        // From here the old server goes, so cancellation no longer returns to it.
        await KillServerNamespaceAsync().ConfigureAwait(false);
        using (var limit = new CancellationTokenSource(s_statusTimeout))
        {
            string[] arguments = ["-c", SwapScript, "sh", DataDirectory, staging, WalDirectory ?? string.Empty, walStaging ?? string.Empty];
            ProcessResult swapped = await _account.RunAsync("/bin/sh", arguments, _environment, limit.Token).ConfigureAwait(false);
            swapped.EnsureSuccess("/bin/sh", arguments);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            HoldPort();
            cancellationToken.ThrowIfCancellationRequested();
        }

        ReleaseHeldPort();
        string[] command = ["criu", "restore", "--images-dir", Path.Join(checkpoint.Directory, "images"), "--restore-detached", "--tcp-close"];
        bool restored = false;
        try
        {
            ProcessResult result = await RunCriuAsync(command, copy: null, _options.RevertGate, "revert", cancellationToken).ConfigureAwait(false);
            result.EnsureSuccess(command[0], command[1..]);
            restored = true;
        }
        finally
        {
            if (!restored)
            {
                // A restore that CRIU finished after the revert was canceled is killed again.
                await KillServerNamespaceAsync().ConfigureAwait(false);
                HoldPort();
            }
        }

        _requiresShutdown = true;
    }

    /// <summary>
    /// Runs CRIU as root with the checkpoint script, and lets it finish once the caller cancels.
    /// </summary>
    /// <remarks>
    /// Killing CRIU partway through a dump leaves the server's processes stopped or changed, and partway through a
    /// restore it leaves processes half restored. Once canceled, CRIU may therefore finish within
    /// <see cref="PostgresTestClusterOptions.ShutdownTimeout"/>, and only then is it killed with everything below it,
    /// including the processes it restored and has not yet let go.
    /// </remarks>
    /// <param name="command">CRIU's command line.</param>
    /// <param name="copy">Where a dump's script copies the data directory, or null.</param>
    /// <param name="gate">A FIFO that the script reads before it continues, or null.</param>
    /// <param name="operation">The operation that runs CRIU, which a message names.</param>
    /// <param name="cancellationToken">Cancels the operation once CRIU has finished.</param>
    /// <returns>CRIU's result.</returns>
    /// <exception cref="InvalidOperationException">CRIU did not finish in time after the operation was canceled.</exception>
    [SupportedOSPlatform("linux")]
    private async Task<ProcessResult> RunCriuAsync(string[] command, string? copy, string? gate, string operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DirectoryInfo scripts = Directory.CreateTempSubdirectory("ankus-criu-");
        try
        {
            string script = Path.Join(scripts.FullName, "action.sh");
            await File.WriteAllTextAsync(script, CheckpointScript.ReplaceLineEndings("\n") + "\n", CancellationToken.None).ConfigureAwait(false);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string[] run =
            [
                "env", "ANKUS_DATA=" + DataDirectory, "ANKUS_COPY=" + (copy ?? string.Empty), "ANKUS_GATE=" + (gate ?? string.Empty),
                .. command, "--action-script", script, "--log-file", "/dev/stderr",
            ];
            using var ending = new CancellationTokenSource();
            Task<ProcessResult> running = RootCommand.RunAsync(run, ending.Token);
            // Task<TResult>.ConfigureAwait rejects SuppressThrowing, so the ending awaits CRIU through its Task.
            Task ended = running;
            try
            {
                return await running.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                using (var waiting = new CancellationTokenSource())
                {
                    Task limit = Task.Delay(_options.ShutdownTimeout, _options.TimeProvider, waiting.Token);
                    Task finished = await Task.WhenAny(running, limit).ConfigureAwait(false);
                    await waiting.CancelAsync().ConfigureAwait(false);
                    if (finished != running)
                    {
                        await ending.CancelAsync().ConfigureAwait(false);
                        await ended.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        throw new InvalidOperationException(
                            $"criu did not finish within ShutdownTimeout ({_options.ShutdownTimeout}) of the {operation} being canceled, and was killed.");
                    }
                }

                // The operation's cancellation is reported in place of CRIU's own result.
                await ended.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
        }
        finally
        {
            scripts.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Kills the running server with every process in its IPC namespace, as root, and waits until they have exited.
    /// The namespace's shared memory goes with its last process.
    /// </summary>
    private async Task KillServerNamespaceAsync()
    {
        if (ReadPostmasterIdentity() is not { } identity)
        {
            return;
        }

        using var limit = new CancellationTokenSource(s_statusTimeout);
        string[] command = ["/bin/sh", "-c", KillNamespaceScript, "sh", identity.Process.ToString(CultureInfo.InvariantCulture), DataDirectory];
        try
        {
            _ = await RootCommand.RunCheckedAsync(command, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The server's processes did not exit within {s_statusTimeout.TotalSeconds} seconds of being killed.");
        }
    }
}
