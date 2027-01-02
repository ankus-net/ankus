using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ankus.PgConfig;

namespace Ankus.Testing;

public sealed partial class PostgresTestCluster
{
    /// <summary>
    /// Runs <c>pg_upgrade --check</c> from this stopped cluster to another installation, and reports whether the
    /// clusters are compatible.
    /// </summary>
    /// <remarks>
    /// The check runs against a new cluster that <c>initdb</c> creates for it, as <see cref="UpgradeAsync"/> would, and
    /// removes it afterward. This cluster is left as it was. A check that is canceled or runs out of
    /// <see cref="PostgresTestUpgradeOptions.Timeout"/> returns once the servers <c>pg_upgrade</c> started have shut
    /// down. A server that has not written <c>postmaster.pid</c> within
    /// <see cref="PostgresTestClusterOptions.ShutdownTimeout"/> is ended, which leaves no shared memory behind because
    /// PostgreSQL creates it only after writing the file.
    /// </remarks>
    /// <param name="options">The installation to upgrade to and the new server's settings.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>What <c>pg_upgrade</c> found.</returns>
    /// <exception cref="ArgumentException">The options select no installation, or two.</exception>
    /// <exception cref="InvalidOperationException">
    /// The server is running, another stop or start has not finished, or <c>initdb</c> failed.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task<PostgresTestUpgradeReport> CheckUpgradeAsync(PostgresTestUpgradeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));
        PostgresInstallation target = await ResolveUpgradeInstallationAsync(options, cancellationToken).ConfigureAwait(false);
        TaskCompletionSource transition = BeginTransition();
        try
        {
            await RequireStoppedForUpgradeAsync(cancellationToken).ConfigureAwait(false);
            using var budget = new CancellationTokenSource(options.Timeout, _options.TimeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            var cluster = new PostgresTestCluster(CreateUpgradeOptions(options, target), target, Port, Password);
            try
            {
                return await cluster.RunUpgradeAsync(this, check: true, options.Timeout, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"pg_upgrade --check did not finish within {options.Timeout}.", error);
            }
            finally
            {
                await cluster.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Upgrades this stopped cluster to another installation with <c>pg_upgrade</c>, and starts the upgraded cluster
    /// on this cluster's port.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>initdb</c> creates the new cluster with this cluster's superuser, password, locale and data checksum setting,
    /// and the upgrade copies every database into it, as <c>pg_upgrade</c>'s default copy mode does. The upgraded
    /// cluster keeps this cluster's <c>pg_hba.conf</c> lines, TLS files, client certificates, log handling and port,
    /// and gets its own data directory. This cluster keeps its data and its binding of the port, which passes to the
    /// upgraded cluster, so it can start again once the upgraded one is disposed.
    /// </para>
    /// <para>
    /// On Unix, while <c>pg_upgrade</c> runs, the old cluster's <c>pg_hba.conf</c> begins with a <c>local</c> line that
    /// trusts the superuser, since <c>pg_upgrade</c> connects through a private socket directory. The file is restored
    /// afterward.
    /// </para>
    /// <para>
    /// An upgrade that is canceled or runs out of <see cref="PostgresTestUpgradeOptions.Timeout"/> returns once the
    /// servers <c>pg_upgrade</c> started have shut down, and this cluster can then start again. A server that has not
    /// written <c>postmaster.pid</c> within <see cref="PostgresTestClusterOptions.ShutdownTimeout"/> is ended, which
    /// leaves no shared memory behind because PostgreSQL creates it only after writing the file.
    /// </para>
    /// </remarks>
    /// <param name="options">The installation to upgrade to and the upgraded server's settings.</param>
    /// <param name="cancellationToken">Cancels the upgrade.</param>
    /// <returns>The upgraded, running cluster, owned by the caller.</returns>
    /// <exception cref="ArgumentException">The options select no installation, or two.</exception>
    /// <exception cref="InvalidOperationException">
    /// The server is running, another stop or start has not finished, or the upgrade or the upgraded server failed. The
    /// message holds <c>pg_upgrade</c>'s report.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task<PostgresTestCluster> UpgradeAsync(PostgresTestUpgradeOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));
        PostgresInstallation target = await ResolveUpgradeInstallationAsync(options, cancellationToken).ConfigureAwait(false);
        TaskCompletionSource transition = BeginTransition();
        try
        {
            await RequireStoppedForUpgradeAsync(cancellationToken).ConfigureAwait(false);
            return await CreateAsync(CreateUpgradeOptions(options, target), target, Port, Password,
                (cluster, _, token) => cluster.UpgradeFromAsync(this, options.Timeout, token), options.Timeout, "The upgrade", "Timeout", cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Finds the installation an upgrade moves to.
    /// </summary>
    private static async Task<PostgresInstallation> ResolveUpgradeInstallationAsync(PostgresTestUpgradeOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Installation is PostgresInstallation given)
        {
            PostgresTestSelection.RejectSecondChoice(options.PostgresMajor, options.PgConfigPath);
            return given;
        }

        if (options.PostgresMajor is not null || options.PgConfigPath is not null)
        {
            return await PostgresTestSelection.ChooseAsync(options.PostgresMajor, options.PgConfigPath, cancellationToken).ConfigureAwait(false);
        }

        throw new ArgumentException("Select the installation to upgrade to with Installation, PostgresMajor or PgConfigPath.", nameof(options));
    }

    private async Task RequireStoppedForUpgradeAsync(CancellationToken cancellationToken)
    {
        if (await IsRunningAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Stop the cluster before upgrading it.");
        }
    }

    private PostgresTestClusterOptions CreateUpgradeOptions(PostgresTestUpgradeOptions options, PostgresInstallation target)
        => _options.ForInstallation(target, options.PostgreSqlConfiguration ?? _options.PostgreSqlConfiguration,
            options.DataDirectoryBase ?? Path.GetDirectoryName(DataDirectory)!, options.SharedDirectory);

    /// <summary>
    /// Upgrades a source cluster into this new cluster and starts it.
    /// </summary>
    private async Task UpgradeFromAsync(PostgresTestCluster source, TimeSpan timeout, CancellationToken cancellationToken)
    {
        PostgresTestUpgradeReport report = await RunUpgradeAsync(source, check: false, timeout, cancellationToken).ConfigureAwait(false);
        if (!report.Succeeded)
        {
            throw new InvalidOperationException("pg_upgrade failed.\n" + report.Output);
        }

        await WriteHostBasedAuthenticationAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        _requiresShutdown = true;
        await StartServerAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates this new cluster's data directory with <c>initdb</c> and runs <c>pg_upgrade</c> from the source into it.
    /// </summary>
    /// <param name="source">The stopped cluster to upgrade.</param>
    /// <param name="check">Whether to run <c>pg_upgrade --check</c>.</param>
    /// <param name="timeout">The upgrade's <see cref="PostgresTestUpgradeOptions.Timeout"/>.</param>
    /// <param name="cancellationToken">Cancels the upgrade.</param>
    /// <returns>The tool's report.</returns>
    private async Task<PostgresTestUpgradeReport> RunUpgradeAsync(PostgresTestCluster source, bool check, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        string[] checksums = await source.GetUpgradeChecksumArgumentsAsync(Installation.Version.Major, cancellationToken).ConfigureAwait(false);
        await InitializeDataDirectoryAsync(checksums, source, cancellationToken).ConfigureAwait(false);
        string work = DataDirectory + ".upgrade";
        string rulesPath = Path.Join(source.DataDirectory, "pg_hba.conf");
        string? rules = null;
        try
        {
            // A creation canceled once the directory exists still deletes it below.
            await _account.CreateDirectoryAsync(work, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows() && _options.HostBasedAuthentication is not null)
            {
                // pg_upgrade reaches both servers through its socket directory, which the harness's lines do not cover.
                rules = _account.ReadFile(rulesPath);
                string user = "\"" + _options.UserName.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                await _account.WriteFileAsync(rulesPath, $"local all {user} trust\n" + rules, cancellationToken).ConfigureAwait(false);
            }

            var environment = new Dictionary<string, string?>(_environment, StringComparer.Ordinal);
            if (Password is not null)
            {
                // On Windows, pg_upgrade connects to both servers over TCP with the superuser's password.
                string passwordFile = Path.Join(work, "pgpass");
                await _account.WritePrivateFileAsync(passwordFile,
                    $"*:*:*:{EscapePasswordFileField(_options.UserName)}:{EscapePasswordFileField(Password)}\n", cancellationToken).ConfigureAwait(false);
                environment.TryAdd("PGPASSFILE", passwordFile);
            }

            foreach (string name in s_clearedClientVariables)
            {
                environment.TryAdd(name, null);
            }

            environment.TryAdd("PGHOST", ServerAddress);
            environment.TryAdd("PGPORT", null);
            environment.TryAdd("PGUSER", null);
            // pg_upgrade starts and stops each server with pg_ctl, which waits this long. The wait outlasts the upgrade's
            // budget and the wait for postmaster.pid after it, so pg_ctl stays a starting server's parent until a
            // canceled upgrade has stopped or ended that server.
            TimeSpan budget = _useValgrind ? timeout + TimeSpan.FromMinutes(1) : timeout;
            environment["PGCTLTIMEOUT"] = GetTimeoutSeconds(budget + _options.ShutdownTimeout + s_statusTimeout);
            int oldPort;
            int newPort;
            using (PortReservation oldReservation = PortReservation.Create())
            using (PortReservation newReservation = PortReservation.Create())
            {
                oldPort = oldReservation.Port;
                newPort = newReservation.Port;
            }

            var arguments = new List<string>
            {
                "--old-bindir", source.Installation.BinDirectory, "--new-bindir", Installation.BinDirectory,
                "--old-datadir", source.DataDirectory, "--new-datadir", DataDirectory, "--username", _options.UserName,
                "--old-port", oldPort.ToString(CultureInfo.InvariantCulture), "--new-port", newPort.ToString(CultureInfo.InvariantCulture),
            };
            if (SocketDirectory is not null)
            {
                arguments.AddRange(["--socketdir", SocketDirectory]);
            }

            if (Installation.Version.Major >= 15)
            {
                arguments.Add("--no-sync");
            }

            if (check)
            {
                arguments.Add("--check");
            }

            ProcessResult result = await RunUpgradeToolAsync(source, arguments, environment, work, cancellationToken).ConfigureAwait(false);
            var output = new StringBuilder(result.StandardOutput);
            if (result.StandardError.Length > 0)
            {
                output.AppendLine().Append(result.StandardError);
            }

            if (result.ExitCode != 0)
            {
                // PostgreSQL 13 and 14 write their logs and reports to the working directory, and later majors to
                // pg_upgrade_output.d in the new data directory.
                IReadOnlyList<string> files =
                [
                    .. await _account.ListFilesAsync(work, cancellationToken).ConfigureAwait(false),
                    .. await _account.ListFilesAsync(Path.Join(DataDirectory, "pg_upgrade_output.d"), cancellationToken).ConfigureAwait(false),
                ];
                foreach (string file in files.Where(static file => file.EndsWith(".txt", StringComparison.Ordinal) ||
                    file.EndsWith(".log", StringComparison.Ordinal)))
                {
                    output.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"--- {file} ---").Append(_account.ReadFile(file));
                }
            }

            return new PostgresTestUpgradeReport(result.ExitCode == 0, output.ToString());
        }
        finally
        {
            try
            {
                if (rules is not null)
                {
                    await _account.WriteFileAsync(rulesPath, rules, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                _account.DeleteDirectory(work);
            }
        }
    }

    /// <summary>
    /// Runs <c>pg_upgrade</c> and, when it is canceled, ends it and stops or ends the servers it started in both data
    /// directories before returning.
    /// </summary>
    /// <param name="source">The cluster being upgraded.</param>
    /// <param name="arguments">The arguments to <c>pg_upgrade</c>.</param>
    /// <param name="environment">The environment to run it with.</param>
    /// <param name="workingDirectory">The directory it runs in.</param>
    /// <param name="cancellationToken">Cancels the upgrade.</param>
    /// <returns>The tool's result.</returns>
    private async Task<ProcessResult> RunUpgradeToolAsync(PostgresTestCluster source, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment, string workingDirectory, CancellationToken cancellationToken)
    {
        (long Process, long StartTime)? sourcePrevious = source.ReadPostmasterIdentity();
        (long Process, long StartTime)? previous = ReadPostmasterIdentity();
        long startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var ending = new CancellationTokenSource();
        int toolId = 0;
        DateTime toolStart = default;
        Task<ProcessResult> upgrading = _account.RunAsync(GetToolPath("pg_upgrade"), arguments, environment, ending.Token,
            workingDirectory: workingDirectory, terminateProcessTree: false, awaitDescendants: true,
            started: process => (toolId, toolStart) = (process.Id, OperatingSystem.IsWindows() ? process.StartTime : default));
        try
        {
            return await upgrading.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await EndUpgradeToolAsync(source, upgrading, ending, toolId, toolStart,
                () => source.HasNewPostmasterFile(sourcePrevious, startedAt) || HasNewPostmasterFile(previous, startedAt))
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Ends a canceled <c>pg_upgrade</c> once the servers and tools it started have exited, stopping each server that
    /// has written <c>postmaster.pid</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>pg_upgrade</c> starts each server with <c>pg_ctl</c>, which exits once the server is ready and leaves it
    /// outside <c>pg_upgrade</c>'s process tree. Ending that tree would miss a ready server and kill a starting one
    /// without a shutdown, so any server that <c>postmaster.pid</c> names is stopped instead, which also ends a tool
    /// that was using it and the <c>pg_ctl</c> that was starting it.
    /// </para>
    /// <para>
    /// On Linux and macOS, <c>pg_upgrade</c> is stopped with <c>SIGSTOP</c>, so it starts nothing more and stays the
    /// parent of what it started. It runs under a shell, which goes on running. On Windows it is ended, and its
    /// process object keeps its ID, through which its descendants are found. A server that has not written the file within
    /// <see cref="PostgresTestClusterOptions.ShutdownTimeout"/> is ended with <c>pg_ctl</c>, which is still its parent,
    /// and so leaves no shared memory behind.
    /// </para>
    /// </remarks>
    /// <param name="source">The cluster being upgraded.</param>
    /// <param name="upgrading">The run, which completes once the tool's output has closed.</param>
    /// <param name="ending">Ends the process that the runner started.</param>
    /// <param name="toolId">The ID of that process, which is <c>sudo</c> for another account.</param>
    /// <param name="toolStart">When that process started on Windows.</param>
    /// <param name="written">Tells whether a server that <c>pg_upgrade</c> started has written <c>postmaster.pid</c>.</param>
    /// <returns>A task completing once the tool and its servers have exited.</returns>
    private async Task EndUpgradeToolAsync(PostgresTestCluster source, Task<ProcessResult> upgrading, CancellationTokenSource ending,
        int toolId, DateTime toolStart, Func<bool> written)
    {
        int[] tool = [];
        using Process? windowsTool = OperatingSystem.IsWindows() ? OpenStartedProcess(toolId, toolStart) : null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                await ending.CancelAsync().ConfigureAwait(false);
            }
            else
            {
                // The first process that is not sudo's own is the shell that waits for pg_upgrade's descendants, and
                // pg_upgrade is its child. Stopping pg_upgrade leaves every process that this one or sudo started
                // running, which on macOS keeps this process able to reap its other children.
                tool = [.. (await ServerProcessTree.FindServerAsync(toolId, s_statusTimeout).ConfigureAwait(false)).Take(1)];
                if (tool.Length > 0)
                {
                    await _account.SignalAsync("STOP", tool).ConfigureAwait(false);
                    await ServerProcessTree.WaitUntilStoppedAsync(tool, s_statusTimeout).ConfigureAwait(false);
                }
            }

            using var waiting = new CancellationTokenSource(_options.ShutdownTimeout, _options.TimeProvider);
            bool limited = false;
            long deadline = 0;
            while (true)
            {
                bool finished = tool.Length == 0
                    ? upgrading.IsCompleted
                    : (await FindUpgradeDescendantsAsync(tool[0]).ConfigureAwait(false)).Length == 0;
                await source.StopServerIfRunningAsync().ConfigureAwait(false);
                await StopServerIfRunningAsync().ConfigureAwait(false);
                if (finished)
                {
                    break;
                }

                if (limited && Environment.TickCount64 >= deadline)
                {
                    throw new InvalidOperationException(
                        $"pg_upgrade's servers and tools did not exit within {s_statusTimeout.TotalSeconds} seconds of being ended.");
                }

                if (waiting.IsCancellationRequested && !limited)
                {
                    limited = true;
                    deadline = Environment.TickCount64 + (long)s_statusTimeout.TotalMilliseconds;
                    if (tool.Length > 0)
                    {
                        int[] descendants = await FindUpgradeDescendantsAsync(tool[0]).ConfigureAwait(false);
                        await EndUnlessWrittenAsync(descendants, written).ConfigureAwait(false);
                    }
                    else
                    {
                        windowsTool?.Kill(entireProcessTree: true);
                    }

                    continue;
                }

                await Task.WhenAny(upgrading, Task.Delay(TimeSpan.FromMilliseconds(20), CancellationToken.None)).ConfigureAwait(false);
            }
        }
        finally
        {
            if (tool.Length > 0)
            {
                await _account.SignalAsync("KILL", tool).ConfigureAwait(false);
            }

            await ending.CancelAsync().ConfigureAwait(false);
        }

        if (await Task.WhenAny(upgrading, Task.Delay(s_statusTimeout, CancellationToken.None)).ConfigureAwait(false) != upgrading)
        {
            throw new InvalidOperationException($"pg_upgrade did not exit within {s_statusTimeout.TotalSeconds} seconds of being ended.");
        }
    }

    /// <summary>
    /// Lists the processes that a stopped <c>pg_upgrade</c> started and that have not exited.
    /// </summary>
    private static async Task<int[]> FindUpgradeDescendantsAsync(int tool)
    {
        using var listing = new CancellationTokenSource(s_statusTimeout);
        return await ServerProcessTree.FindDescendantsAsync(tool, listing.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads this stopped cluster's data checksum version with <c>pg_controldata</c>, and chooses the <c>initdb</c>
    /// argument that gives a new cluster the same setting, which <c>pg_upgrade</c> requires. <c>initdb</c> enables
    /// checksums by default from PostgreSQL 18.
    /// </summary>
    /// <param name="targetMajor">The new cluster's major version.</param>
    /// <param name="cancellationToken">Cancels <c>pg_controldata</c>.</param>
    /// <returns>The arguments.</returns>
    private async Task<string[]> GetUpgradeChecksumArgumentsAsync(int targetMajor, CancellationToken cancellationToken)
    {
        // pg_upgrade reads pg_controldata in English with the same environment.
        var environment = new Dictionary<string, string?>(_environment, StringComparer.Ordinal)
        {
            ["LC_ALL"] = null,
            ["LANGUAGE"] = null,
            ["LANG"] = OperatingSystem.IsWindows() ? "en" : null,
            ["LC_MESSAGES"] = "C",
        };
        ProcessResult result = await _account.RunCheckedAsync(GetToolPath("pg_controldata"), ["-D", DataDirectory], environment,
            cancellationToken).ConfigureAwait(false);
        const string Label = "Data page checksum version:";
        string? line = result.StandardOutput.Split('\n').FirstOrDefault(static line => line.StartsWith(Label, StringComparison.Ordinal));
        if (line is null || !int.TryParse(line.AsSpan(Label.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int version))
        {
            throw new InvalidOperationException("pg_controldata did not report the data checksum version:\n" + result.StandardOutput);
        }

        return version != 0 ? ["--data-checksums"] : targetMajor >= 18 ? ["--no-data-checksums"] : [];
    }

    /// <summary>
    /// Copies another cluster's TLS files and client certificates into this cluster's data directory.
    /// </summary>
    private async Task CopyTlsFilesAsync(PostgresTestCluster source, CancellationToken cancellationToken)
    {
        if (_options.CertificateAuthority is not null)
        {
            string[] certificates = ["server.crt", "root.crt"];
            foreach (string name in certificates)
            {
                await _account.WriteFileAsync(Path.Join(DataDirectory, name), _account.ReadFile(Path.Join(source.DataDirectory, name)),
                    cancellationToken).ConfigureAwait(false);
            }

            await _account.WritePrivateFileAsync(Path.Join(DataDirectory, "server.key"),
                _account.ReadFile(Path.Join(source.DataDirectory, "server.key")), cancellationToken).ConfigureAwait(false);
        }

        int clientCertificates = Volatile.Read(ref source._clientCertificates);
        if (clientCertificates > 0)
        {
            await _account.CopyDirectoryAsync(Path.Join(source.DataDirectory, ClientCertificateDirectory),
                Path.Join(DataDirectory, ClientCertificateDirectory), walDestination: null, cancellationToken).ConfigureAwait(false);
            _clientCertificates = clientCertificates;
        }
    }
}
