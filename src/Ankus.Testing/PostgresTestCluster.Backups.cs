using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Ankus.Testing;

public sealed partial class PostgresTestCluster
{
    /// <summary>
    /// The settings that choose how a server recovers. A copied <c>postgresql.auto.conf</c> loses them before the new
    /// cluster's own are written, since PostgreSQL rejects a file that names two kinds of recovery target.
    /// </summary>
    private static readonly HashSet<string> s_recoverySettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "primary_conninfo", "primary_slot_name", "recovery_target", "recovery_target_action", "recovery_target_inclusive",
        "recovery_target_lsn", "recovery_target_name", "recovery_target_time", "recovery_target_timeline", "recovery_target_xid",
        "restore_command",
    };

    /// <summary>
    /// The characters PostgreSQL allows in a replication slot's name.
    /// </summary>
    private static readonly SearchValues<char> s_slotNameCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    /// <summary>
    /// The characters that end a setting's name in a configuration line.
    /// </summary>
    private static readonly SearchValues<char> s_settingNameEnd = SearchValues.Create(" \t=");

    /// <summary>
    /// The files whose presence starts a server in archive recovery or as a standby.
    /// </summary>
    private static readonly string[] s_signalFiles = ["recovery.signal", "standby.signal"];

    /// <summary>
    /// The backups and copies taken of this cluster, which name their directories.
    /// </summary>
    private int _backups;

    /// <summary>
    /// Selects what a cluster started from a backup waits for before it is returned.
    /// </summary>
    private enum RecoveryWait
    {
        /// <summary>
        /// <c>pg_ctl start -w</c> reports the server ready, or a standby accepting connections.
        /// </summary>
        Ready,

        /// <summary>
        /// Recovery has ended and the server accepts writes.
        /// </summary>
        Recovered,

        /// <summary>
        /// Recovery has paused at its target.
        /// </summary>
        Paused,

        /// <summary>
        /// The server has shut down at its target.
        /// </summary>
        Stopped,

        /// <summary>
        /// The standby's WAL receiver streams from its primary.
        /// </summary>
        Streaming,
    }

    /// <summary>
    /// Gets the account that owns the data directory and runs the server.
    /// </summary>
    internal PostgresServerAccount Account => _account;

    /// <summary>
    /// Takes a base backup of the running server with the installation's <c>pg_basebackup</c>, including the WAL that
    /// makes it consistent, for new clusters to start from.
    /// </summary>
    /// <remarks>
    /// <c>pg_basebackup</c> connects over TCP as the superuser, with <c>--checkpoint=fast</c> and
    /// <c>--wal-method=stream</c>, and the backup holds the server's settings, <c>pg_hba.conf</c> and TLS files. The
    /// backup is a directory beside the data directory, removed when it is disposed. It stays usable after this cluster
    /// is stopped or disposed.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the backup.</param>
    /// <returns>The backup, owned by the caller.</returns>
    /// <exception cref="InvalidOperationException"><c>pg_basebackup</c> failed, such as when the server is stopped.</exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task<PostgresTestBackup> CreateBaseBackupAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        string directory = CreateBackupDirectoryPath();
        WalArchive? archive = _archive?.Acquire();
        try
        {
            await RunBaseBackupAsync(directory, slotName: null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _account.DeleteDirectory(directory);
            archive?.Release();
            throw;
        }

        return new PostgresTestBackup(this, directory, archive, isBaseBackup: true);
    }

    /// <summary>
    /// Copies the stopped server's data directory, as an operator's file-level backup of a cleanly stopped server does,
    /// for new clusters to start from.
    /// </summary>
    /// <remarks>
    /// The copy keeps each file's permissions and is a directory beside the data directory, removed when it is disposed.
    /// A write-ahead log kept apart through <see cref="PostgresTestClusterOptions.WalDirectoryBase"/> is copied into the
    /// copy's <c>pg_wal</c>, and a cluster started from it keeps its log apart as its own options say.
    /// A cluster started from it in <see cref="PostgresRecoveryMode.Crash"/> mode continues on the same timeline from
    /// the point the server stopped, and can take this cluster's place with its <see cref="Port"/>.
    /// </remarks>
    /// <param name="cancellationToken">Cancels copying.</param>
    /// <returns>The copy, owned by the caller.</returns>
    /// <exception cref="InvalidOperationException">The server is running, or another stop or start has not finished.</exception>
    /// <exception cref="NotSupportedException">
    /// The data directory holds a link other than a <c>pg_wal</c> that <see cref="PostgresTestClusterOptions.WalDirectoryBase"/>
    /// made, such as a tablespace's.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task<PostgresTestBackup> CopyDataDirectoryAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource transition = BeginTransition();
        try
        {
            if (await IsRunningAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Stop the cluster before copying its data directory.");
            }

            string directory = CreateBackupDirectoryPath();
            WalArchive? archive = _archive?.Acquire();
            try
            {
                await _account.CopyDirectoryAsync(DataDirectory, directory, walDestination: null, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _account.DeleteDirectory(directory);
                archive?.Release();
                throw;
            }

            return new PostgresTestBackup(this, directory, archive, isBaseBackup: false);
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Starts a streaming standby of this running cluster from a new base backup, and waits until it streams.
    /// </summary>
    /// <remarks>
    /// The standby is a hot standby that accepts read-only connections. Its <c>primary_conninfo</c> connects to this
    /// cluster's address and port as the superuser, and when this cluster archives WAL, its <c>restore_command</c> reads
    /// the archive. It keeps this cluster's settings, users, <c>pg_hba.conf</c> lines and TLS files, and gets its own
    /// data directory, socket directory and server log. <see cref="PromoteAsync(CancellationToken)"/> promotes it.
    /// </remarks>
    /// <param name="options">The standby's slot, failover slot settings and port, or null for defaults.</param>
    /// <param name="cancellationToken">Cancels the backup and startup.</param>
    /// <returns>The standby, owned by the caller.</returns>
    /// <exception cref="ArgumentException">The options are invalid, such as failover slots without a slot name.</exception>
    /// <exception cref="NotSupportedException">Failover slots need PostgreSQL 17 or later.</exception>
    /// <exception cref="InvalidOperationException"><c>pg_basebackup</c> failed or the standby did not start.</exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task<PostgresTestCluster> StartStandbyAsync(PostgresTestStandbyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PostgresTestStandbyOptions();
        ValidatePort(options.Port);
        ArgumentNullException.ThrowIfNull(options.PostgreSqlConfiguration, nameof(options));
        if (options.SlotName is not null)
        {
            ValidateSlotName(options.SlotName);
        }

        if (options.FailoverSlots)
        {
            if (options.SlotName is null)
            {
                throw new ArgumentException("Failover slots need SlotName, which the standby uses as primary_slot_name.", nameof(options));
            }

            if (Installation.Version.Major < 17)
            {
                throw new NotSupportedException(
                    $"Failover slots need PostgreSQL 17 or later; this cluster runs PostgreSQL {Installation.Version.Major}.");
            }
        }

        ThrowIfDisposed();
        var settings = new List<string>();
        if (_archive is not null)
        {
            settings.Add("restore_command = " + QuoteSetting(_archive.RestoreCommand));
        }

        settings.Add("primary_conninfo = " + QuoteSetting(CreatePrimaryConnection(options.ApplicationName, options.FailoverSlots)));
        if (options.SlotName is not null)
        {
            settings.Add("primary_slot_name = " + QuoteSetting(options.SlotName));
        }

        if (options.FailoverSlots)
        {
            settings.Add("sync_replication_slots = on");
            settings.Add("hot_standby_feedback = on");
        }

        string directory = CreateBackupDirectoryPath();
        try
        {
            await RunBaseBackupAsync(directory, options.SlotName, cancellationToken).ConfigureAwait(false);
            var plan = new RecoveryPlan("standby.signal", settings, options.PostgreSqlConfiguration, RecoveryWait.Streaming);
            return await StartCopyAsync(directory, _archive, options.Port, plan, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _account.DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// Promotes the standby or paused archive recovery with <c>pg_ctl promote</c> and waits until it accepts writes on
    /// a new timeline.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting.</param>
    /// <returns>A task completing after promotion.</returns>
    /// <exception cref="InvalidOperationException">
    /// The server is not in recovery, or another stop or start has not finished.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task PromoteAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource transition = BeginTransition();
        try
        {
            string[] arguments = ["promote", "-D", DataDirectory, "-w", "-t", GetTimeoutSeconds(_options.StartupTimeout)];
            await _account.RunCheckedAsync(Installation.PgCtlPath, arguments, _environment, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Starts a new cluster from a backup of this cluster.
    /// </summary>
    /// <param name="backup">The backup.</param>
    /// <param name="options">How the new cluster recovers.</param>
    /// <param name="cancellationToken">Cancels copying and startup.</param>
    /// <returns>The new cluster.</returns>
    internal Task<PostgresTestCluster> StartFromBackupAsync(PostgresTestBackup backup, PostgresTestRestoreOptions options,
        CancellationToken cancellationToken)
    {
        ValidatePort(options.Port);
        ArgumentNullException.ThrowIfNull(options.PostgreSqlConfiguration, nameof(options));
        if (!Enum.IsDefined(options.Recovery))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Recovery, "Select a defined recovery mode.");
        }

        if (!Enum.IsDefined(options.RecoveryTargetAction))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.RecoveryTargetAction, "Select a defined recovery target action.");
        }

        if (options.Recovery == PostgresRecoveryMode.Crash && (options.RecoveryTarget is not null || options.RecoveryTargetTimeline is not null))
        {
            throw new ArgumentException(
                "A recovery target or timeline needs archive or standby recovery; PostgreSQL ignores them in crash recovery.", nameof(options));
        }

        if (options.RecoveryTargetTimeline is string timeline && timeline != "latest" && timeline != "current" &&
            (!uint.TryParse(timeline, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) || id == 0))
        {
            throw new ArgumentException("Select 'latest', 'current' or a timeline ID from 1 as the recovery target timeline.", nameof(options));
        }

        var settings = new List<string>();
        string? signal = null;
        if (options.Recovery != PostgresRecoveryMode.Crash)
        {
            signal = options.Recovery == PostgresRecoveryMode.Archive ? "recovery.signal" : "standby.signal";
            if (backup.Archive is not null)
            {
                settings.Add("restore_command = " + QuoteSetting(backup.Archive.RestoreCommand));
            }
            else if (options.Recovery == PostgresRecoveryMode.Archive)
            {
                // Archive recovery requires a restore_command. This one finds no file, so recovery replays the backup's
                // own WAL and the segments in pg_wal.
                settings.Add("restore_command = " + QuoteSetting(WalArchive.EmptyRestoreCommand));
            }

            if (options.Recovery == PostgresRecoveryMode.Standby)
            {
                settings.Add("primary_conninfo = " + QuoteSetting(CreatePrimaryConnection(applicationName: null, includeDatabase: false)));
            }

            if (options.RecoveryTarget is PostgresRecoveryTarget target)
            {
                settings.Add(target.Setting + " = " + QuoteSetting(target.Value));
                settings.Add("recovery_target_inclusive = " + (options.RecoveryTargetInclusive ? "on" : "off"));
                settings.Add("recovery_target_action = " + options.RecoveryTargetAction switch
                {
                    PostgresRecoveryTargetAction.Pause => "pause",
                    PostgresRecoveryTargetAction.Promote => "promote",
                    _ => "shutdown",
                });
            }

            if (options.RecoveryTargetTimeline is not null)
            {
                settings.Add("recovery_target_timeline = " + QuoteSetting(options.RecoveryTargetTimeline));
            }
        }

        RecoveryWait wait = options.RecoveryTarget is null
            ? options.Recovery == PostgresRecoveryMode.Archive ? RecoveryWait.Recovered : RecoveryWait.Ready
            : options.RecoveryTargetAction switch
            {
                PostgresRecoveryTargetAction.Pause => RecoveryWait.Paused,
                PostgresRecoveryTargetAction.Promote => RecoveryWait.Recovered,
                _ => RecoveryWait.Stopped,
            };
        var plan = new RecoveryPlan(signal, settings, options.PostgreSqlConfiguration, wait);
        return StartCopyAsync(backup.DataDirectory, backup.Archive, options.Port, plan, cancellationToken);
    }

    /// <summary>
    /// Starts a new cluster with this cluster's settings from a copy of a backup's directory.
    /// </summary>
    private Task<PostgresTestCluster> StartCopyAsync(string source, WalArchive? sourceArchive, int? port, RecoveryPlan plan,
        CancellationToken cancellationToken)
    {
        int clientCertificates = Volatile.Read(ref _clientCertificates);
        return CreateAsync(_options, Installation, port, Password,
            (cluster, reservation, token) => cluster.RestoreAsync(source, sourceArchive, plan, clientCertificates, reservation, token),
            cancellationToken);
    }

    /// <summary>
    /// Copies a backup into this new cluster's data directory, writes its recovery settings and signal file, starts the
    /// server and waits for the plan's state.
    /// </summary>
    private async Task RestoreAsync(string source, WalArchive? sourceArchive, RecoveryPlan plan, int clientCertificates,
        PortReservation? reservation, CancellationToken cancellationToken)
    {
        await CreateDirectoriesAsync(cancellationToken).ConfigureAwait(false);
        _restoreArchive = sourceArchive?.Acquire();
        if (WalDirectory is not null)
        {
            await _account.CreateDirectoryAsync(Path.GetDirectoryName(WalDirectory)!, cancellationToken).ConfigureAwait(false);
        }

        await _account.CopyDirectoryAsync(source, DataDirectory, WalDirectory, cancellationToken).ConfigureAwait(false);
        _clientCertificates = clientCertificates;
        foreach (string signal in s_signalFiles)
        {
            await _account.DeleteFileAsync(Path.Join(DataDirectory, signal), cancellationToken).ConfigureAwait(false);
        }

        await WritePasswordFileAsync(cancellationToken).ConfigureAwait(false);
        string autoConfiguration = Path.Join(DataDirectory, "postgresql.auto.conf");
        var configuration = new StringBuilder();
        IEnumerable<string> kept = _account.ReadFile(autoConfiguration).Split('\n')
            .Select(static line => line.TrimEnd('\r'))
            .Where(static line => line.Length > 0 && !s_recoverySettings.Contains(GetSettingName(line)));
        foreach (string line in kept)
        {
            configuration.AppendLine(line);
        }

        foreach (string setting in plan.Settings)
        {
            configuration.AppendLine(setting);
        }

        foreach (string setting in plan.Configuration)
        {
            configuration.AppendLine(setting);
        }

        AppendHarnessConfiguration(configuration);
        await _account.WriteFileAsync(autoConfiguration, configuration.ToString(), cancellationToken).ConfigureAwait(false);
        if (plan.SignalFile is not null)
        {
            await _account.WriteFileAsync(Path.Join(DataDirectory, plan.SignalFile), string.Empty, cancellationToken).ConfigureAwait(false);
        }

        reservation?.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        _requiresShutdown = true;
        await StartServerAsync(mayStop: plan.Wait == RecoveryWait.Stopped, cancellationToken).ConfigureAwait(false);
        await WaitForRecoveryAsync(plan.Wait, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until a started server reaches the state a recovery plan expects.
    /// </summary>
    private async Task WaitForRecoveryAsync(RecoveryWait wait, CancellationToken cancellationToken)
    {
        TimeSpan interval = TimeSpan.FromMilliseconds(100);
        if (wait == RecoveryWait.Stopped)
        {
            while (await IsRunningAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(interval, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
            }

            await WaitForServerLogReleaseAsync().ConfigureAwait(false);
            if (!ReadServerLog().Contains("shutdown at recovery target", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The server stopped before it reached its recovery target.");
            }

            HoldPort();
            return;
        }

        string? query = wait switch
        {
            RecoveryWait.Recovered => "SELECT NOT pg_is_in_recovery()",
            RecoveryWait.Paused => "SELECT pg_is_wal_replay_paused()",
            RecoveryWait.Streaming => "SELECT EXISTS (SELECT FROM pg_stat_wal_receiver WHERE status = 'streaming')",
            _ => null,
        };
        if (query is null)
        {
            return;
        }

        await using NpgsqlConnection connection = await OpenConnectionAsync("postgres", "ankus-setup", cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(query, connection);
        while (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
        {
            await Task.Delay(interval, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs <c>pg_basebackup</c> against this server into a new directory.
    /// </summary>
    /// <param name="directory">The backup's directory, which must not exist.</param>
    /// <param name="slotName">A physical slot that <c>pg_basebackup</c> creates and streams from, or null.</param>
    /// <param name="cancellationToken">Cancels the backup.</param>
    /// <returns>A task completing after the backup.</returns>
    private async Task RunBaseBackupAsync(string directory, string? slotName, CancellationToken cancellationToken)
    {
        var arguments = new List<string>
        {
            "-D", directory, "-h", ServerAddress, "-p", Port.ToString(CultureInfo.InvariantCulture), "-U", _options.UserName,
            "--wal-method=stream", "--checkpoint=fast", "--no-password", "--no-sync",
        };
        if (slotName is not null)
        {
            arguments.AddRange(["--create-slot", "--slot=" + slotName]);
        }

        await _account.RunCheckedAsync(GetToolPath("pg_basebackup"), arguments, CreateServerEnvironment(), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the connection string a standby's WAL receiver uses to reach this server as the superuser.
    /// </summary>
    /// <param name="applicationName">The name the WAL receiver reports, or null for PostgreSQL's default.</param>
    /// <param name="includeDatabase">Whether to name the test database, which slot synchronization needs.</param>
    /// <returns>The connection string.</returns>
    private string CreatePrimaryConnection(string? applicationName, bool includeDatabase)
    {
        var connection = new StringBuilder();
        connection.Append(CultureInfo.InvariantCulture, $"host={ServerAddress} port={Port} user={QuoteConnectionValue(_options.UserName)}");
        if (Password is not null)
        {
            connection.Append(" password=").Append(Password);
        }

        if (applicationName is not null)
        {
            connection.Append(" application_name=").Append(QuoteConnectionValue(applicationName));
        }

        if (includeDatabase)
        {
            connection.Append(" dbname=").Append(QuoteConnectionValue(_options.DatabaseName));
        }

        return connection.ToString();
    }

    /// <summary>
    /// Quotes a libpq connection string value, where a backslash escapes the next character.
    /// </summary>
    private static string QuoteConnectionValue(string value)
        => "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Reads the setting a <c>postgresql.auto.conf</c> line assigns, or an empty name for a comment.
    /// </summary>
    private static string GetSettingName(string line)
    {
        ReadOnlySpan<char> text = line.AsSpan().TrimStart();
        if (text.IsEmpty || text[0] == '#')
        {
            return string.Empty;
        }

        int end = text.IndexOfAny(s_settingNameEnd);
        return (end < 0 ? text : text[..end]).ToString();
    }

    /// <summary>
    /// Creates the path of a new backup of this cluster, beside its data directory.
    /// </summary>
    private string CreateBackupDirectoryPath()
        => DataDirectory + ".backup-" + Interlocked.Increment(ref _backups).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Gets the path of one of the installation's programs.
    /// </summary>
    private string GetToolPath(string name) => Path.Join(Installation.BinDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);

    private void ThrowIfDisposed()
    {
        lock (_shutdownLock)
        {
            ObjectDisposedException.ThrowIf(_shutdownTask is not null, this);
        }
    }

    private static void ValidatePort(int? port)
    {
        if (port is int value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(port));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 65535, nameof(port));
        }
    }

    /// <summary>
    /// Checks a replication slot's name as PostgreSQL does: lowercase letters, digits and underscores, up to 63.
    /// </summary>
    private static void ValidateSlotName(string name)
    {
        if (name.Length is 0 or > 63 || name.AsSpan().ContainsAnyExcept(s_slotNameCharacters))
        {
            throw new ArgumentException(
                $"Replication slot name '{name}' must be 1 to 63 lowercase letters, digits and underscores.", nameof(name));
        }
    }

    /// <summary>
    /// Describes how a cluster started from a backup recovers.
    /// </summary>
    /// <param name="signalFile">The signal file to write, or null for crash recovery.</param>
    /// <param name="settings">The recovery settings the harness writes.</param>
    /// <param name="configuration">The test's settings, which follow.</param>
    /// <param name="wait">The state the start waits for.</param>
    private sealed class RecoveryPlan(string? signalFile, IReadOnlyList<string> settings, IReadOnlyList<string> configuration, RecoveryWait wait)
    {
        /// <summary>
        /// Gets the signal file to write, or null for crash recovery.
        /// </summary>
        internal string? SignalFile { get; } = signalFile;

        /// <summary>
        /// Gets the recovery settings the harness writes.
        /// </summary>
        internal IReadOnlyList<string> Settings { get; } = settings;

        /// <summary>
        /// Gets the test's settings, which follow the recovery settings.
        /// </summary>
        internal IReadOnlyList<string> Configuration { get; } = configuration;

        /// <summary>
        /// Gets the state the start waits for.
        /// </summary>
        internal RecoveryWait Wait { get; } = wait;
    }
}
