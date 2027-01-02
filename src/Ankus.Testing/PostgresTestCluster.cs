using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ankus.PgConfig;
using Npgsql;

namespace Ankus.Testing;

/// <summary>
/// Owns a pgrx-style, per-invocation PostgreSQL cluster and runs backend tests in rollback-only transactions.
/// Dispose the cluster after all parallel test sessions finish. Normal process exit also attempts shutdown.
/// </summary>
public sealed partial class PostgresTestCluster : IAsyncDisposable
{
    /// <summary>
    /// The allowance for a <c>pg_ctl status</c> check, which only reads the server's PID file.
    /// </summary>
    private static readonly TimeSpan s_statusTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] s_clearedClientVariables = ["PGCHANNELBINDING", "PGCLIENTENCODING", "PGCONNECT_TIMEOUT",
        "PGDATABASE", "PGGSSDELEGATION", "PGGSSENCMODE", "PGGSSLIB", "PGHOSTADDR", "PGKRBSRVNAME", "PGPASSFILE", "PGPASSWORD",
        "PGREQUIREPEER", "PGREQUIRESSL", "PGSERVICE", "PGSERVICEFILE", "PGSSLCERT", "PGSSLCRL", "PGSSLCRLDIR", "PGSSLKEY",
        "PGSSLMAXPROTOCOLVERSION", "PGSSLMINPROTOCOLVERSION", "PGSSLMODE", "PGSSLROOTCERT", "PGSSLSNI", "PGTARGETSESSIONATTRS"];

    /// <summary>
    /// The loopback address the server listens on and every harness connection uses.
    /// </summary>
    private const string ServerAddress = "127.0.0.1";

    /// <summary>
    /// The data directory's subdirectory that holds client certificates copied for the server's own connections.
    /// </summary>
    private const string ClientCertificateDirectory = "ankus-client-certificates";

    /// <summary>
    /// The libpq password file in the data directory that gives the server's own processes the superuser's password.
    /// </summary>
    internal const string PasswordFileName = "ankus-pgpass";

    private readonly PostgresTestClusterOptions _options;
    private readonly IReadOnlyDictionary<string, string?> _environment;

    /// <summary>
    /// Whether the server runs under Valgrind, from the options or ankus test --valgrind.
    /// </summary>
    private readonly bool _useValgrind;
    private readonly PostgresTestLog _log;
    private readonly PostgresServerAccount _account;
    private readonly Lock _shutdownLock = new();
    private Task? _shutdownTask;

    /// <summary>
    /// The latest <see cref="StopAsync(PostgresShutdownMode, CancellationToken)"/> or
    /// <see cref="StartAsync(CancellationToken)"/> call, which disposal waits for.
    /// </summary>
    private Task? _transition;

    /// <summary>
    /// The ports of stopped servers, each bound without listening, with the cluster that stopped. A cluster that starts
    /// on one of these ports takes the binding over, so a restored, copied or upgraded cluster can take a stopped
    /// cluster's place.
    /// </summary>
    private static readonly Dictionary<int, (PostgresTestCluster Owner, StoppedPortHold Hold)> s_heldPorts = [];

    private static readonly Lock s_heldPortsLock = new();

    /// <summary>
    /// The client certificates copied into the data directory.
    /// </summary>
    private int _clientCertificates;

    /// <summary>
    /// The WAL archive this cluster's server writes, or null when <see cref="PostgresTestClusterOptions.ArchiveWal"/> is
    /// off. Backups of this cluster and clusters restored from them share it, and the last of them to go deletes it.
    /// </summary>
    private WalArchive? _archive;

    /// <summary>
    /// The archive of the cluster this one was restored or started from, which its <c>restore_command</c> reads, or null.
    /// </summary>
    private WalArchive? _restoreArchive;

    /// <summary>
    /// PostgreSQL's report when a server process reads <c>pg_control</c> while another process rewrites it. On Windows
    /// every server process reads the file again without a lock as it starts, so it can see a partial copy.
    /// </summary>
    private const string TornControlFileRead = "FATAL:  incorrect checksum in control file";

    /// <summary>
    /// The connection attempts allowed when backends exit after reading a partial <c>pg_control</c>.
    /// </summary>
    private const int MaximumConnectionAttempts = 3;

    private readonly Lock _tornControlFileReadLock = new();

    /// <summary>
    /// The partial <c>pg_control</c> reads already found in the server log.
    /// </summary>
    private int _tornControlFileReads;

    /// <summary>
    /// Requires definitive native shutdown until pg_ctl confirms the attempted server is stopped.
    /// </summary>
    private bool _requiresShutdown;

    private PostgresTestCluster(PostgresTestClusterOptions options, PostgresInstallation installation, int port, string? password)
    {
        _options = options;
        Installation = installation;
        _environment = new Dictionary<string, string?>(options.ProcessEnvironment);
        _useValgrind = options.UseValgrind || TestCommandContext.UseValgrind;
        _account = PostgresServerAccount.Create(options.RunAs ?? TestCommandContext.RunAs);
        Port = port;
        Password = password;
        string invocation = $"{installation.Version.Major}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        string? session = TestCommandContext.SessionDirectory;
        DataDirectory = Path.GetFullPath(Path.Join(TestCommandContext.DataDirectory ?? options.DataDirectoryBase, invocation));
        PasswordFilePath = Password is null ? null : Path.Join(DataDirectory, PasswordFileName);
        WalDirectory = options.WalDirectoryBase is null ? null : Path.GetFullPath(Path.Join(options.WalDirectoryBase, invocation));
        LogFilePath = Path.GetFullPath(Path.Join(options.LogDirectory, $"{invocation}.log"));
        // Another account writes its server log beside the data directory it owns; reads copy it to the retained log.
        _log = _account.Name is null ? new(LogFilePath) : new(LogFilePath, _account, DataDirectory + ".log");
        SocketDirectory = OperatingSystem.IsWindows()
            ? null
            : session is null || _account.Name is not null
                ? Path.Join(SelectSocketRoot(Path.GetTempPath(), _account.Name is not null, OperatingSystem.IsMacOS()), $"ak-{Guid.NewGuid():N}")
                : Path.Join(session, $"s-{Guid.NewGuid():N}");
    }

    /// <summary>
    /// Selects the parent of a cluster's Unix socket directory. PostgreSQL's socket path must fit the platform's
    /// <c>sun_path</c>, so a temporary directory too long for it, such as a CI work directory, gives way to <c>/tmp</c>,
    /// where PostgreSQL's own test clusters keep their sockets. Another account cannot use the caller's private
    /// temporary directory, and macOS temporary directories are always too long.
    /// </summary>
    /// <param name="temporary">The caller's temporary directory.</param>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    /// <param name="macOS">Whether the platform limits socket paths to 103 bytes, as macOS does; Linux allows 107.</param>
    /// <returns>The directory beneath which the socket directory is created.</returns>
    internal static string SelectSocketRoot(string temporary, bool otherAccount, bool macOS)
    {
        if (otherAccount || macOS)
        {
            return "/tmp";
        }

        // The longest socket path is the socket directory plus "/.s.PGSQL.65535".
        int longest = Encoding.UTF8.GetByteCount(Path.Join(temporary, "ak-" + new string('0', 32), ".s.PGSQL.65535"));
        return longest <= 107 ? temporary : "/tmp";
    }

    /// <summary>
    /// Gets the installation whose tools and backend serve this cluster.
    /// </summary>
    public PostgresInstallation Installation { get; }

    /// <summary>
    /// Gets the bootstrap superuser that the harness connects as.
    /// </summary>
    public string UserName => _options.UserName;

    /// <summary>
    /// Gets the superuser's random password, or null when the cluster keeps <c>initdb</c>'s <c>trust</c> rules because
    /// <see cref="PostgresTestClusterOptions.HostBasedAuthentication"/> is null.
    /// </summary>
    /// <remarks>
    /// The server's own processes find it through <c>PGPASSFILE</c>, a libpq password file in the data directory that
    /// only the server's account can read. Its one line names this server's address, port and superuser, so a backend's
    /// connection to its own server needs only a database name, and a connection to any other server gets no password
    /// from it. Another cluster's backends cannot log in as this superuser.
    /// </remarks>
    public string? Password { get; }

    /// <summary>
    /// Gets the password file that <c>PGPASSFILE</c> names for the server's processes, or null when
    /// <see cref="Password"/> is null.
    /// </summary>
    internal string? PasswordFilePath { get; }

    /// <summary>
    /// Gets the copy of <see cref="PostgresTestClusterOptions.CertificateAuthority"/>'s certificate in the data
    /// directory, or null when TLS is off. The server's own processes can read it, so a connection a backend opens with
    /// <c>sslmode=verify-full</c> can name it as <c>sslrootcert</c>.
    /// </summary>
    public string? RootCertificatePath => _options.CertificateAuthority is null ? null : Path.Join(DataDirectory, "root.crt");

    /// <summary>
    /// Gets the unique PGDATA directory, removed after a successful shutdown.
    /// </summary>
    public string DataDirectory { get; }

    /// <summary>
    /// Gets the directory that holds the write-ahead log, which <c>pg_wal</c> links to, or null when the log stays in the
    /// data directory. Disposal removes it.
    /// </summary>
    /// <remarks>
    /// It is a unique directory beneath <see cref="PostgresTestClusterOptions.WalDirectoryBase"/>.
    /// </remarks>
    public string? WalDirectory { get; }

    /// <summary>
    /// Gets the Unix socket directory, or null when Windows uses loopback TCP only.
    /// </summary>
    public string? SocketDirectory { get; }

    /// <summary>
    /// Gets the directory the server's <c>archive_command</c> copies each finished WAL segment to, or null when
    /// <see cref="PostgresTestClusterOptions.ArchiveWal"/> is off.
    /// </summary>
    /// <remarks>
    /// Clusters started from this cluster's backups, copies and standbys read it with <c>restore_command</c>. It is
    /// removed once this cluster and every backup and cluster that reads it are disposed.
    /// </remarks>
    public string? WalArchiveDirectory => _archive?.Directory;

    /// <summary>
    /// Gets the loopback TCP port selected for this invocation.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// Gets the retained server log path.
    /// </summary>
    /// <remarks>
    /// On Windows, <see cref="ReadServerLog"/> refreshes this file with native file and Event Log messages.
    /// Disposal also refreshes the file to retain shutdown diagnostics.
    /// </remarks>
    public string LogFilePath { get; }

    /// <summary>
    /// Gets the file the server writes its stderr to, which on Windows is separate from <see cref="LogFilePath"/>.
    /// </summary>
    internal string NativeLogFilePath => _log.NativeFilePath;

    /// <summary>
    /// Initializes a fresh cluster, waits for readiness, and creates its test database.
    /// A failed startup attempts shutdown and retains the server log in the reported diagnostic.
    /// </summary>
    /// <remarks>
    /// If another process claims an automatically selected port before PostgreSQL binds it, startup retries with a new
    /// cluster and port, up to three attempts within the same startup timeout. Explicit ports are never replaced;
    /// collisions and other startup failures are reported immediately.
    /// On Windows, PostgreSQL starts each server process by reading <c>pg_control</c> again, and a process that starts
    /// while another rewrites the file can read a partial copy and exit with <c>incorrect checksum in control file</c>.
    /// A startup that ends that way is retried with a new cluster under the same three-attempt limit.
    /// Failed attempts remove their data and socket directories and retain their server logs. A startup that is
    /// canceled or times out first shuts down a server that has begun to start, and ends one that has not written
    /// <c>postmaster.pid</c> within <see cref="PostgresTestClusterOptions.ShutdownTimeout"/>. One canceled while
    /// <c>initdb</c> runs lets it finish first, since the <c>postgres</c> process it runs removes its shared memory
    /// only when it exits on its own, and ends an <c>initdb</c> that has not finished within the shutdown timeout.
    /// </remarks>
    /// <param name="options">The installation and invocation settings.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>The ready cluster, owned by the caller.</returns>
    /// <exception cref="InvalidOperationException">
    /// PostgreSQL failed to start or did not finish within <see cref="PostgresTestClusterOptions.StartupTimeout"/>. The
    /// message includes the server log's path and text.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<PostgresTestCluster> StartAsync(
        PostgresTestClusterOptions options,
        CancellationToken cancellationToken = default)
        => StartAsync(options, beforeStart: null, cancellationToken);

    /// <summary>
    /// Starts a cluster with a per-invocation handoff callback for deterministic startup contention tests.
    /// </summary>
    /// <param name="options">The installation and invocation settings.</param>
    /// <param name="beforeStart">Runs before startup with the automatic-port reservation, or null for an explicit port.</param>
    /// <param name="cancellationToken">Cancels the complete initialization and readiness operation.</param>
    /// <returns>The ready cluster, owned by the caller.</returns>
    internal static async Task<PostgresTestCluster> StartAsync(
        PostgresTestClusterOptions options,
        Action<PostgresTestCluster, PortReservation?>? beforeStart,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DatabaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.UserName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.StartupTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ShutdownTimeout, TimeSpan.Zero);
        if (options.Port is int port)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        }

        ValidateHostBasedAuthentication(options.HostBasedAuthentication);
        PostgresInstallation installation;
        if (options.Installation is PostgresInstallation given)
        {
            PostgresTestSelection.RejectSecondChoice(options.PostgresMajor, options.PgConfigPath);
            if (!options.ChosenInstallation)
            {
                TestCommandContext.ValidateInstallation(given);
            }

            installation = given;
        }
        else if (options.PostgresMajor is not null || options.PgConfigPath is not null)
        {
            installation = await PostgresTestSelection.ChooseAsync(options.PostgresMajor, options.PgConfigPath, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            throw new ArgumentException("Select the cluster's PostgreSQL with Installation, PostgresMajor or PgConfigPath.", nameof(options));
        }

        bool useValgrind = options.UseValgrind || TestCommandContext.UseValgrind;
        if (useValgrind && OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Valgrind requires a supported Unix platform; native Windows PostgreSQL cannot run under Valgrind.");
        }

        if (options.Checkpointable)
        {
            await RequireCheckpointsAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (useValgrind)
        {
            try
            {
                (await ProcessRunner.RunAsync("valgrind", ["--version"], options.ProcessEnvironment, cancellationToken).ConfigureAwait(false))
                    .EnsureSuccess("valgrind", ["--version"]);
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new InvalidOperationException("Install Valgrind and make its executable available on PATH before using Valgrind.", error);
            }
        }

        // Hexadecimal digits need no quoting in a connection string.
        string? password = options.HostBasedAuthentication is null ? null : Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        return await CreateAsync(options, installation, options.Port, password,
            (cluster, reservation, token) => cluster.InitializeAsync(reservation, beforeStart, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a cluster and runs its first start within <see cref="PostgresTestClusterOptions.StartupTimeout"/>. A start
    /// that loses an automatic port to another process, or whose server process read a partial <c>pg_control</c>, is
    /// retried with a new cluster, up to three attempts. A failed attempt's cluster is disposed and its log reported.
    /// </summary>
    /// <param name="options">The cluster's settings.</param>
    /// <param name="installation">The installation that serves the cluster.</param>
    /// <param name="explicitPort">The requested port, or null to reserve an automatic one for each attempt.</param>
    /// <param name="password">The superuser's password, or null for <c>trust</c> authentication.</param>
    /// <param name="initialize">Prepares the data directory and starts the server of one attempt.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>The started cluster, owned by the caller.</returns>
    private static Task<PostgresTestCluster> CreateAsync(PostgresTestClusterOptions options, PostgresInstallation installation,
        int? explicitPort, string? password, Func<PostgresTestCluster, PortReservation?, CancellationToken, Task> initialize,
        CancellationToken cancellationToken)
        => CreateAsync(options, installation, explicitPort, password, initialize, budgetLimit: null, "PostgreSQL startup", "StartupTimeout",
            cancellationToken);

    /// <summary>
    /// Creates a cluster and runs its first start, as the other overload does, within a given time.
    /// </summary>
    /// <param name="options">The cluster's settings.</param>
    /// <param name="installation">The installation that serves the cluster.</param>
    /// <param name="explicitPort">The requested port, or null to reserve an automatic one for each attempt.</param>
    /// <param name="password">The superuser's password, or null for <c>trust</c> authentication.</param>
    /// <param name="initialize">Prepares the data directory and starts the server of one attempt.</param>
    /// <param name="budgetLimit">The time all attempts may take, or null for the options' startup timeout.</param>
    /// <param name="operation">The operation a failure's message names.</param>
    /// <param name="limitName">The setting that holds the time, which a timeout's message names.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>The started cluster, owned by the caller.</returns>
    private static async Task<PostgresTestCluster> CreateAsync(PostgresTestClusterOptions options, PostgresInstallation installation,
        int? explicitPort, string? password, Func<PostgresTestCluster, PortReservation?, CancellationToken, Task> initialize,
        TimeSpan? budgetLimit, string operation, string limitName, CancellationToken cancellationToken)
    {
        bool useValgrind = options.UseValgrind || TestCommandContext.UseValgrind;
        TimeSpan startup = budgetLimit ?? options.StartupTimeout;
        TimeSpan limit = useValgrind ? startup + TimeSpan.FromMinutes(1) : startup;
        using var budget = new CancellationTokenSource(limit, options.TimeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        const int MaximumAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            // A requested port is used as given; otherwise a free one stays reserved until the server binds it.
            using PortReservation? reservation = explicitPort is null ? PortReservation.Create() : null;
            int selectedPort = explicitPort ?? reservation!.Port;
            var cluster = new PostgresTestCluster(options, installation, selectedPort, password);
            AppDomain.CurrentDomain.ProcessExit += cluster.OnProcessExit;
            try
            {
                await initialize(cluster, reservation, timeout.Token).ConfigureAwait(false);
                return cluster;
            }
            catch (Exception error)
            {
                string log = string.Empty;
                Exception? diagnosticFailure = null;
                try
                {
                    log = cluster.ReadServerLog();
                }
                // codeql[cs/catch-of-all-exceptions] A startup failure is reported together with any cleanup or log failure that followed it.
                catch (Exception logError)
                {
                    diagnosticFailure = logError;
                }

                try
                {
                    await cluster.DisposeAsync().ConfigureAwait(false);
                }
                // codeql[cs/catch-of-all-exceptions] A startup failure is reported together with any cleanup or log failure that followed it.
                catch (Exception cleanupError)
                {
                    Exception[] failures = diagnosticFailure is null ? [error, cleanupError] : [error, diagnosticFailure, cleanupError];
                    throw new AggregateException($"Startup and cleanup failed. Log: {cluster.LogFilePath}\n{log}", failures);
                }

                if (diagnosticFailure is not null)
                {
                    throw new AggregateException($"Startup and diagnostic collection failed. Log: {cluster.LogFilePath}", error, diagnosticFailure);
                }

                if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                // pg_ctl's own -t outlasts the budget, which ends startup as a failure with its log.
                if (budget.IsCancellationRequested)
                {
                    throw new InvalidOperationException($"{operation} exceeded {limitName} ({limit}).\nLog: {cluster.LogFilePath}\n{log}", error);
                }

                // A server process that read a partial pg_control can be an auxiliary one, whose exit restarts the server,
                // so a startup it ended begins again with a fresh cluster.
                if (attempt < MaximumAttempts &&
                    ((explicitPort is null && cluster.HasPortCollision(log)) || log.Contains(TornControlFileRead, StringComparison.Ordinal)))
                {
                    continue;
                }

                throw new InvalidOperationException(
                    $"{operation} failed: {error.Message}\nLog: {cluster.LogFilePath}\n{log}", error);
            }
        }
    }

    /// <summary>
    /// Opens an unpooled connection to the test database. The caller owns the connection.
    /// </summary>
    /// <remarks>
    /// A backend that exits with <c>incorrect checksum in control file</c> before the connection is established, as
    /// one that starts on Windows while another process rewrites <c>pg_control</c> can, is replaced by up to two more
    /// attempts. Other connection failures are reported at once.
    /// </remarks>
    /// <param name="cancellationToken">Cancels connection establishment.</param>
    /// <returns>An open connection.</returns>
    public Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        => OpenConnectionAsync(_options.DatabaseName, "ankus-setup", cancellationToken);

    /// <summary>
    /// Creates the settings of an unpooled connection to the test database as the superuser, with TLS off, which a test
    /// can change before it connects, for example to require TLS or to log in as another role.
    /// </summary>
    /// <returns>New settings owned by the caller.</returns>
    public NpgsqlConnectionStringBuilder CreateConnectionStringBuilder() => new()
    {
        Host = ServerAddress,
        Port = Port,
        Database = _options.DatabaseName,
        Username = _options.UserName,
        Password = Password,
        Pooling = false,
        IncludeErrorDetail = true,
        Enlist = false,
        Timeout = GetConnectionTimeoutSeconds(_options.StartupTimeout),
        CommandTimeout = 30,
        SslMode = SslMode.Disable,
    };

    /// <summary>
    /// Stops the server in the chosen mode and keeps its data directory, so <see cref="StartAsync(CancellationToken)"/>
    /// can start it again.
    /// </summary>
    /// <remarks>
    /// This runs <c>pg_ctl stop -m</c> and waits up to <see cref="PostgresTestClusterOptions.ShutdownTimeout"/>. A smart
    /// shutdown that times out while clients stay connected leaves the server refusing new connections, and a fast or
    /// immediate stop can still end it. While the server is stopped, the cluster keeps its port bound without listening,
    /// so connections are refused and the operating system assigns the port to no other cluster or outgoing connection
    /// before <see cref="StartAsync(CancellationToken)"/>. On macOS a socket bound to the port connects to a private
    /// loopback peer, because macOS makes connections to a bound socket that does not listen wait for a timeout; there
    /// a listener from the same account that allows address reuse can still bind the port, as beside any connection. If
    /// another socket has the port when the server stops, such as another account's closed connections on macOS, the
    /// cluster keeps trying to bind it.
    /// </remarks>
    /// <param name="mode">How the server stops. The default is <see cref="PostgresShutdownMode.Fast"/>.</param>
    /// <param name="cancellationToken">Cancels waiting and ends <c>pg_ctl</c>; the server may still stop.</param>
    /// <returns>A task completing after the server has stopped.</returns>
    /// <exception cref="InvalidOperationException">The server is not running, or another stop or start has not finished.</exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task StopAsync(PostgresShutdownMode mode = PostgresShutdownMode.Fast, CancellationToken cancellationToken = default)
    {
        string name = mode switch
        {
            PostgresShutdownMode.Smart => "smart",
            PostgresShutdownMode.Fast => "fast",
            PostgresShutdownMode.Immediate => "immediate",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Select a defined shutdown mode."),
        };
        TaskCompletionSource transition = BeginTransition();
        try
        {
            if (!await IsRunningAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The cluster's server is not running.");
            }

            string[] arguments = ["stop", "-D", DataDirectory, "-m", name, "-w", "-t", GetTimeoutSeconds(_options.ShutdownTimeout)];
            await _account.RunCheckedAsync(Installation.PgCtlPath, arguments, _environment, cancellationToken).ConfigureAwait(false);
            await WaitForServerLogReleaseAsync().ConfigureAwait(false);
            HoldPort();
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Starts a server that <see cref="StopAsync(PostgresShutdownMode, CancellationToken)"/> stopped, on the same data
    /// directory, port and settings, and waits until it accepts connections. After an immediate shutdown, the server
    /// first replays its write-ahead log, as after a crash.
    /// </summary>
    /// <remarks>
    /// This waits up to <see cref="PostgresTestClusterOptions.StartupTimeout"/>. On Linux PostgreSQL binds beside the
    /// socket that held the port while the server was stopped, so the cluster keeps it until <c>pg_ctl start</c>
    /// returns. Windows never lets the server bind beside it, and macOS refuses a server run as another account, so there
    /// the cluster releases it just before <c>pg_ctl start</c>, and only the moment until PostgreSQL binds the port
    /// remains for another socket to take it.
    /// A start that times out or is canceled returns once the new server has written <c>postmaster.pid</c> or has
    /// exited, and <see cref="StopAsync(PostgresShutdownMode, CancellationToken)"/> or disposal then stops a server
    /// that is still starting. A server that has not written the file within
    /// <see cref="PostgresTestClusterOptions.ShutdownTimeout"/> is ended, which leaves no shared memory behind because
    /// PostgreSQL creates it only after writing the file.
    /// </remarks>
    /// <param name="cancellationToken">
    /// Cancels waiting and ends <c>pg_ctl</c> once the new server has written <c>postmaster.pid</c> or has exited; the
    /// server may still start. A server that has not written the file within
    /// <see cref="PostgresTestClusterOptions.ShutdownTimeout"/> is ended.
    /// </param>
    /// <returns>A task completing when the server is ready.</returns>
    /// <exception cref="InvalidOperationException">
    /// The server is already running, another stop or start has not finished, or PostgreSQL failed to start or did not
    /// finish within <see cref="PostgresTestClusterOptions.StartupTimeout"/>. A failure to start includes the server log's
    /// path and text.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource transition = BeginTransition();
        try
        {
            if (await IsRunningAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The cluster's server is already running.");
            }

            TimeSpan limit = _useValgrind ? _options.StartupTimeout + TimeSpan.FromMinutes(1) : _options.StartupTimeout;
            using var budget = new CancellationTokenSource(limit, _options.TimeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    InvalidOperationException failure;
                    try
                    {
                        await StartServerAsync(timeout.Token).ConfigureAwait(false);
                        return;
                    }
                    catch (InvalidOperationException error)
                    {
                        failure = error;
                    }

                    // On Windows a server process can read a partial pg_control while the startup process rewrites it,
                    // and the server it ends can be started again.
                    if (attempt < MaximumConnectionAttempts && FindNewTornControlFileRead() &&
                        !await IsRunningAsync(timeout.Token).ConfigureAwait(false))
                    {
                        continue;
                    }

                    throw new InvalidOperationException(
                        $"PostgreSQL startup failed: {failure.Message}\nLog: {LogFilePath}\n{ReadServerLog()}", failure);
                }
            }
            // pg_ctl's own -t outlasts the budget, which ends startup as a failure with its log. The caller's token
            // still cancels.
            catch (OperationCanceledException error) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw CreateStartupTimeout(limit, LogFilePath, ReadServerLog(), error);
            }
        }
        finally
        {
            transition.SetResult();
        }
    }

    /// <summary>
    /// Copies a client certificate into the data directory for the server's own connections, such as a subscription or
    /// a foreign server that logs in with it. The copied key is readable only by the server's account, which libpq
    /// requires on Unix when <see cref="PostgresTestClusterOptions.RunAs"/> runs the server as another account.
    /// </summary>
    /// <param name="certificate">Files from <see cref="PostgresTestCertificateAuthority.CreateClientCertificate(string)"/>.</param>
    /// <param name="cancellationToken">Cancels copying.</param>
    /// <returns>The copied files, removed with the data directory.</returns>
    /// <exception cref="ObjectDisposedException">The cluster is disposed.</exception>
    public async Task<PostgresTestClientCertificate> InstallClientCertificateAsync(PostgresTestClientCertificate certificate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        lock (_shutdownLock)
        {
            ObjectDisposedException.ThrowIf(_shutdownTask is not null, this);
        }

        string certificateText = await File.ReadAllTextAsync(certificate.CertificatePath, cancellationToken).ConfigureAwait(false);
        string keyText = await File.ReadAllTextAsync(certificate.KeyPath, cancellationToken).ConfigureAwait(false);
        string rootText = await File.ReadAllTextAsync(certificate.RootCertificatePath, cancellationToken).ConfigureAwait(false);
        string directory = Path.Join(DataDirectory, ClientCertificateDirectory);
        await _account.CreateDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        string name = Interlocked.Increment(ref _clientCertificates).ToString(CultureInfo.InvariantCulture);
        string certificatePath = Path.Join(directory, name + ".crt");
        string keyPath = Path.Join(directory, name + ".key");
        string rootPath = Path.Join(directory, name + "-root.crt");
        await _account.WriteFileAsync(certificatePath, certificateText, cancellationToken).ConfigureAwait(false);
        await _account.WritePrivateFileAsync(keyPath, keyText, cancellationToken).ConfigureAwait(false);
        await _account.WriteFileAsync(rootPath, rootText, cancellationToken).ConfigureAwait(false);
        return new PostgresTestClientCertificate(certificate.UserName, certificatePath, keyPath, rootPath);
    }

    /// <summary>
    /// Creates the failure for a startup that did not finish within its budget.
    /// </summary>
    /// <param name="limit">The startup budget, including Valgrind's extra minute.</param>
    /// <param name="logPath">The server log's path.</param>
    /// <param name="log">The server log's text.</param>
    /// <param name="cause">The cancellation the budget caused.</param>
    /// <returns>The failure to throw.</returns>
    private static InvalidOperationException CreateStartupTimeout(TimeSpan limit, string logPath, string log, Exception cause)
        => new($"PostgreSQL startup exceeded StartupTimeout ({limit}).\nLog: {logPath}\n{log}", cause);

    /// <summary>
    /// Keeps the stopped server's port bound, until this cluster or another one starts on it.
    /// </summary>
    private void HoldPort()
    {
        lock (s_heldPortsLock)
        {
            if (s_heldPorts.Remove(Port, out (PostgresTestCluster Owner, StoppedPortHold Hold) held))
            {
                held.Hold.Dispose();
            }

            s_heldPorts[Port] = (this, StoppedPortHold.Create(Port));
        }
    }

    /// <summary>
    /// Takes the binding a stopped cluster holds on a port, for the server about to start on it.
    /// </summary>
    /// <param name="port">The port the server binds.</param>
    /// <returns>The binding, which the caller disposes, or null when no stopped cluster holds the port.</returns>
    private static StoppedPortHold? TakeHeldPort(int port)
    {
        lock (s_heldPortsLock)
        {
            return s_heldPorts.Remove(port, out (PostgresTestCluster Owner, StoppedPortHold Hold) held) ? held.Hold : null;
        }
    }

    /// <summary>
    /// Releases this cluster's binding of its stopped server's port, unless another cluster has taken it over.
    /// </summary>
    private void ReleaseHeldPort()
    {
        StoppedPortHold? hold = null;
        lock (s_heldPortsLock)
        {
            if (s_heldPorts.TryGetValue(Port, out (PostgresTestCluster Owner, StoppedPortHold Hold) held) && ReferenceEquals(held.Owner, this))
            {
                s_heldPorts.Remove(Port);
                hold = held.Hold;
            }
        }

        hold?.Dispose();
    }

    /// <summary>
    /// Marks the start of a stop or start, which must not overlap another or disposal.
    /// </summary>
    /// <returns>The source to complete when the operation ends.</returns>
    private TaskCompletionSource BeginTransition()
    {
        var transition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_shutdownLock)
        {
            ObjectDisposedException.ThrowIf(_shutdownTask is not null, this);
            if (_transition is { IsCompleted: false })
            {
                throw new InvalidOperationException("Another stop or start of this cluster has not finished.");
            }

            _transition = transition.Task;
        }

        return transition;
    }

    /// <summary>
    /// Reports whether <c>pg_ctl status</c> finds the server running.
    /// </summary>
    private async Task<bool> IsRunningAsync(CancellationToken cancellationToken)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(s_statusTimeout);
        string[] arguments = ["status", "-D", DataDirectory];
        ProcessResult status = await _account.RunAsync(Installation.PgCtlPath, arguments, _environment, probe.Token).ConfigureAwait(false);
        if (status.ExitCode == 3)
        {
            return false;
        }

        status.EnsureSuccess(Installation.PgCtlPath, arguments);
        return true;
    }

    /// <summary>
    /// Executes a SQL test function inside PostgreSQL and rolls its transaction back afterward.
    /// Expected errors must match the server's primary message exactly, as in pgrx.
    /// </summary>
    /// <param name="schema">The SQL schema containing the test function.</param>
    /// <param name="functionName">The zero-argument SQL test function.</param>
    /// <param name="expectedError">An expected server error message, or null for success.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    /// <returns>A task that completes when the backend test and rollback finish.</returns>
    public Task RunTestAsync(
        string schema,
        string functionName,
        string? expectedError = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(schema);
        ArgumentException.ThrowIfNullOrEmpty(functionName);
        return RunInTransactionAsync($"{schema}.{functionName}", async (connection, transaction, token) =>
        {
            string sql = $"SELECT {QuoteIdentifier(schema)}.{QuoteIdentifier(functionName)}()";
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            try
            {
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            catch (PostgresException error) when (expectedError is not null && error.MessageText == expectedError)
            {
                return;
            }

            if (expectedError is not null)
            {
                throw new InvalidOperationException($"Expected PostgreSQL error '{expectedError}', but the test succeeded.");
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Runs a test with its own connection and transaction, rolling back on success, failure, or cancellation.
    /// The callback must not commit or replace the transaction. Parallel callbacks use independent sessions.
    /// </summary>
    /// <param name="testName">The test name used in failure diagnostics.</param>
    /// <param name="test">The test operation.</param>
    /// <param name="cancellationToken">Cancels the connection and test operation.</param>
    /// <returns>A task that completes after rollback.</returns>
    public async Task RunInTransactionAsync(
        string testName,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> test,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(testName);
        ArgumentNullException.ThrowIfNull(test);
        string sessionName = $"ankus-{Guid.NewGuid():N}";
        int backend = 0;
        try
        {
            await using NpgsqlConnection connection = await OpenConnectionAsync(
                _options.DatabaseName, sessionName, cancellationToken).ConfigureAwait(false);
            backend = connection.ProcessID;
            connection.Notice += static (_, notice) => EchoTestMessage(notice.Notice);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await test(connection, transaction, cancellationToken).ConfigureAwait(false);
            // Npgsql's transaction disposal rolls back without the canceled test token.
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // codeql[cs/catch-of-all-exceptions] Every test failure is reported with the server log of its session.
        catch (Exception error)
        {
            string sessionLog = ReadSessionLog(sessionName, backend);
            // A lost connection may mean the backend died; the postmaster reports that shortly after the client notices.
            for (int attempt = 0; attempt < 40 && backend != 0 && error is NpgsqlException and not PostgresException &&
                !sessionLog.Contains($"(PID {backend})", StringComparison.Ordinal); attempt++)
            {
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                sessionLog = ReadSessionLog(sessionName, backend);
            }

            throw new PostgresTestException(testName, sessionLog, error);
        }
    }

    /// <summary>
    /// Gets a writer that receives test messages in this asynchronous flow.
    /// Messages go to standard output when no writer is set.
    /// </summary>
    internal static AsyncLocal<TextWriter?> TestMessageWriter { get; } = new();

    /// <summary>
    /// Writes a message the session receives that contains <c>TMSG: </c>, as pgrx echoes such server log lines to
    /// the test output while the test runs.
    /// </summary>
    /// <param name="notice">The INFO, NOTICE or WARNING message.</param>
    private static void EchoTestMessage(PostgresNotice notice)
    {
        if (notice.MessageText.Contains("TMSG: ", StringComparison.Ordinal))
        {
            (TestMessageWriter.Value ?? Console.Out).WriteLine(notice.InvariantSeverity + ":  " + notice.MessageText);
        }
    }

    /// <summary>
    /// Reads the server log, including startup and shutdown diagnostics.
    /// </summary>
    /// <returns>The available log text.</returns>
    public string ReadServerLog() => _log.Read();

    /// <summary>
    /// Stops PostgreSQL in fast mode and removes owned data and socket directories, retaining logs.
    /// Shutdown uses its own timeout. If shutdown fails, directories remain available for recovery.
    /// A later disposal retries a faulted or canceled shutdown after the native server recovers.
    /// After successful shutdown, a diagnostic read failure is reported after owned directories are removed.
    /// </summary>
    /// <returns>A task that completes after shutdown and cleanup.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_shutdownLock)
        {
            if (_shutdownTask is null || _shutdownTask.IsFaulted || _shutdownTask.IsCanceled)
            {
                _shutdownTask = ShutdownAsync(_transition);
            }

            return new ValueTask(_shutdownTask);
        }
    }

    /// <summary>
    /// Creates the server's environment. As in pg_regress's temporary instance, <c>PGHOST</c>, <c>PGPORT</c> and
    /// <c>PGUSER</c> name this server and its superuser, and the other libpq variables are cleared, so a connection a
    /// backend opens with only a database name, such as a test's second session, reaches this server. When the
    /// superuser has a password, <c>PGPASSFILE</c> names the password file that holds it for this server alone, and
    /// <c>PGPASSWORD</c> stays cleared, so a connection to another server is never offered it and child processes
    /// such as <c>pg_dump</c> do not inherit it. Variables in
    /// <see cref="PostgresTestClusterOptions.ProcessEnvironment"/> take precedence.
    /// </summary>
    /// <returns>The environment for <c>pg_ctl start</c>.</returns>
    private Dictionary<string, string?> CreateServerEnvironment()
    {
        Dictionary<string, string?> environment = new(_environment, StringComparer.Ordinal);
        if (PasswordFilePath is not null)
        {
            // This comes before the cleared variables, which include PGPASSFILE.
            environment.TryAdd("PGPASSFILE", PasswordFilePath);
        }

        foreach (string name in s_clearedClientVariables)
        {
            environment.TryAdd(name, null);
        }

        environment.TryAdd("PGHOST", ServerAddress);
        environment.TryAdd("PGPORT", Port.ToString(CultureInfo.InvariantCulture));
        environment.TryAdd("PGUSER", _options.UserName);
        return environment;
    }

    private async Task InitializeAsync(PortReservation? reservation, Action<PostgresTestCluster, PortReservation?>? beforeStart, CancellationToken cancellationToken)
    {
        await InitializeDataDirectoryAsync([], tlsSource: null, cancellationToken).ConfigureAwait(false);
        await WriteHostBasedAuthenticationAsync(cancellationToken).ConfigureAwait(false);
        beforeStart?.Invoke(this, reservation);
        reservation?.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        _requiresShutdown = true;
        await StartServerAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await OpenConnectionAsync("postgres", "ankus-setup", cancellationToken)
            .ConfigureAwait(false);
        // PostgreSQL 13 and 14 copy the template database through a checkpoint, which can exceed an ordinary
        // command timeout on a busy disk. Bootstrap shares the configured startup budget.
        await using var command = new NpgsqlCommand($"CREATE DATABASE {QuoteIdentifier(_options.DatabaseName)}", connection)
        {
            CommandTimeout = GetConnectionTimeoutSeconds(_options.StartupTimeout),
        };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the parent of the data directory, the log directory and the socket directory, and removes expired logs.
    /// </summary>
    /// <param name="cancellationToken">Cancels creation.</param>
    /// <returns>A task completing after the directories exist.</returns>
    private async Task CreateDirectoriesAsync(CancellationToken cancellationToken)
    {
        await _account.CreateDirectoryAsync(Path.GetDirectoryName(DataDirectory)!, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);
        TestLogRetention.Prune(Path.GetDirectoryName(LogFilePath)!);
        if (SocketDirectory is not null)
        {
            await _account.CreateDirectoryAsync(SocketDirectory, cancellationToken).ConfigureAwait(false);
            if (_account.Name is null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(SocketDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (_options.ArchiveWal)
        {
            _archive = await WalArchive.CreateAsync(_account, DataDirectory + ".archive", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs <c>initdb</c> and writes the harness's files and settings, leaving <c>initdb</c>'s <c>pg_hba.conf</c> and the
    /// server stopped.
    /// </summary>
    /// <param name="initDbArguments">Arguments added to <c>initdb</c>'s, such as a data checksum choice.</param>
    /// <param name="tlsSource">A cluster whose TLS files and client certificates are copied, or null to issue new ones.</param>
    /// <param name="cancellationToken">Cancels initialization.</param>
    /// <returns>A task completing after the data directory is ready to start.</returns>
    private async Task InitializeDataDirectoryAsync(IReadOnlyList<string> initDbArguments, PostgresTestCluster? tlsSource,
        CancellationToken cancellationToken)
    {
        await CreateDirectoriesAsync(cancellationToken).ConfigureAwait(false);
        var arguments = new List<string>
        {
            "-D", DataDirectory, "--encoding=UTF8", "--no-sync", "--username", _options.UserName,
            "-L", _options.SharedDirectory ?? Installation.SharedDirectory,
        };
        if (WalDirectory is not null)
        {
            // initdb creates the directory and links pg_wal to it.
            await _account.CreateDirectoryAsync(Path.GetDirectoryName(WalDirectory)!, cancellationToken).ConfigureAwait(false);
            arguments.AddRange(["--waldir", WalDirectory]);
        }

        arguments.AddRange(await PostgresLocale.GetInitDbArgumentsAsync(_environment, cancellationToken).ConfigureAwait(false));
        arguments.AddRange(initDbArguments);
        string? passwordFile = Password is null ? null : DataDirectory + ".pwfile";
        if (passwordFile is null)
        {
            arguments.Add("--auth=trust");
        }
        else
        {
            // initdb reads the superuser's password from a file. With scram-sha-256 host authentication it stores a SCRAM
            // secret and sets password_encryption to match, which PostgreSQL 13 would otherwise leave at md5.
            arguments.AddRange(["--auth-local=trust", "--auth-host=scram-sha-256", "--pwfile=" + passwordFile]);
        }

        try
        {
            // A write canceled once the file exists still deletes it below.
            if (passwordFile is not null)
            {
                await _account.WritePrivateFileAsync(passwordFile, Password + "\n", cancellationToken).ConfigureAwait(false);
            }

            await RunInitDbAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (passwordFile is not null)
            {
                await _account.DeleteFileAsync(passwordFile, CancellationToken.None).ConfigureAwait(false);
            }
        }

        await WritePasswordFileAsync(cancellationToken).ConfigureAwait(false);
        if (tlsSource is not null)
        {
            await CopyTlsFilesAsync(tlsSource, cancellationToken).ConfigureAwait(false);
        }
        else if (_options.CertificateAuthority is PostgresTestCertificateAuthority authority)
        {
            (string certificate, string key) = authority.CreateServerCertificate(IPAddress.Parse(ServerAddress));
            await _account.WriteFileAsync(Path.Join(DataDirectory, "server.crt"), certificate, cancellationToken).ConfigureAwait(false);
            await _account.WritePrivateFileAsync(Path.Join(DataDirectory, "server.key"), key, cancellationToken).ConfigureAwait(false);
            await _account.WriteFileAsync(Path.Join(DataDirectory, "root.crt"), authority.ExportCertificatePem(), cancellationToken).ConfigureAwait(false);
        }

        var configuration = new StringBuilder();
        // Like PostgreSQL's own TAP clusters, a disposable test cluster skips fsync: crash recovery still replays the
        // operating system's cached WAL, and only durability across an operating system crash is given up.
        // Configuration supplied by the test follows and can enable it again.
        configuration.AppendLine("fsync = off");
        configuration.AppendLine("log_min_messages = info");
        configuration.AppendLine("log_min_duration_statement = 1000");
        // A slow statement's log line would otherwise format its bind parameters as text, and an output function that
        // can't (PostgreSQL 13's for an interval whose hours exceed 32 bits) turns the statement itself into an error.
        configuration.AppendLine("log_parameter_max_length = 0");
        foreach (string setting in _options.PostgreSqlConfiguration)
        {
            configuration.AppendLine(setting);
        }

        AppendHarnessConfiguration(configuration);
        await _account.WriteFileAsync(
            Path.Join(DataDirectory, "postgresql.auto.conf"), configuration.ToString(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Appends the settings the harness owns, which follow the test's own: the server's address, port and socket
    /// directory, its log handling, TLS, and the WAL archive this cluster writes.
    /// </summary>
    /// <param name="configuration">The <c>postgresql.auto.conf</c> text being written.</param>
    private void AppendHarnessConfiguration(StringBuilder configuration)
    {
        // Routing and diagnostic identity belong to the harness, independent of extension settings.
        configuration.AppendLine(CultureInfo.InvariantCulture, $"port = {Port}");
        configuration.AppendLine(CultureInfo.InvariantCulture, $"listen_addresses = '{ServerAddress}'");
        configuration.AppendLine(CultureInfo.InvariantCulture,
            $"unix_socket_directories = {QuoteSetting(SocketDirectory ?? string.Empty)}");
        configuration.AppendLine("log_destination = 'stderr'");
        configuration.AppendLine("logging_collector = off");
        configuration.AppendLine("log_line_prefix = '[%m] [%p] [%c] [%a]: '");
        if (_options.CertificateAuthority is not null)
        {
            // Relative paths name files in the data directory. The authority also verifies client certificates.
            configuration.AppendLine("ssl = on");
            configuration.AppendLine("ssl_cert_file = 'server.crt'");
            configuration.AppendLine("ssl_key_file = 'server.key'");
            configuration.AppendLine("ssl_ca_file = 'root.crt'");
        }

        if (_options.Checkpointable)
        {
            // CRIU keeps the contents of the namespace's System V segments, and of no POSIX ones.
            configuration.AppendLine("dynamic_shared_memory_type = sysv");
        }

        if (_archive is not null)
        {
            configuration.AppendLine("archive_mode = on");
            configuration.AppendLine(CultureInfo.InvariantCulture, $"archive_command = {QuoteSetting(_archive.ArchiveCommand)}");
        }
    }

    /// <summary>
    /// Writes the harness's <c>pg_hba.conf</c> when the cluster restricts connections, replacing <c>initdb</c>'s.
    /// </summary>
    /// <param name="cancellationToken">Cancels writing.</param>
    /// <returns>A task completing after the file is written.</returns>
    private async Task WriteHostBasedAuthenticationAsync(CancellationToken cancellationToken)
    {
        if (_options.HostBasedAuthentication is IReadOnlyList<string> rules)
        {
            await _account.WriteFileAsync(Path.Join(DataDirectory, "pg_hba.conf"), CreateHostBasedAuthentication(rules), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the libpq password file that gives the server's processes the superuser's password for this server,
    /// replacing one a copied data directory brought from another port.
    /// </summary>
    /// <param name="cancellationToken">Cancels writing.</param>
    /// <returns>A task completing after the file is written.</returns>
    private async Task WritePasswordFileAsync(CancellationToken cancellationToken)
    {
        if (Password is not null && PasswordFilePath is not null)
        {
            await _account.DeleteFileAsync(PasswordFilePath, cancellationToken).ConfigureAwait(false);
            // libpq ignores a password file that its group or other accounts can read.
            await _account.WritePrivateFileAsync(PasswordFilePath, CreatePasswordFile(Port, _options.UserName, Password), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs <c>initdb</c> on the data directory, and lets it finish when the start is canceled.
    /// </summary>
    /// <remarks>
    /// <c>initdb</c> runs <c>postgres</c> to create the system catalogs, which removes its shared memory only when it
    /// exits on its own. In bootstrap mode <c>postgres</c> resets its signals to their defaults, so no signal lets it
    /// clean up first. A canceled start therefore waits up to <see cref="PostgresTestClusterOptions.ShutdownTimeout"/>
    /// for <c>initdb</c>, which takes well under a second, and ends it only after that.
    /// </remarks>
    /// <param name="arguments">The arguments to <c>initdb</c>.</param>
    /// <param name="cancellationToken">Cancels the start once <c>initdb</c> has finished.</param>
    /// <returns>A task completing once <c>initdb</c> has succeeded.</returns>
    /// <exception cref="InvalidOperationException">
    /// <c>initdb</c> failed, or had not finished within the shutdown timeout of the start being canceled.
    /// </exception>
    private async Task RunInitDbAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var ending = new CancellationTokenSource();
        int startedId = 0;
        Task running = _account.RunCheckedAsync(Installation.InitDbPath, arguments, _environment, ending.Token,
            started: process => startedId = process.Id);
        try
        {
            await running.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                    await EndInitDbAsync(startedId, running, ending).ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"initdb did not finish within ShutdownTimeout ({_options.ShutdownTimeout}) of the start being canceled, and was ended.");
                }
            }

            // The start's cancellation is reported in place of initdb's own result.
            await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    /// <summary>
    /// Ends an <c>initdb</c> that did not finish in time, and removes the shared memory that the <c>postgres</c>
    /// processes it ran leave behind.
    /// </summary>
    /// <remarks>
    /// On Linux and macOS the processes below <c>initdb</c> are killed until <c>initdb</c>, which reports their failure,
    /// has exited, so none that it starts in the meantime goes unseen. Their System V segments are then removed. On
    /// Windows a server's shared memory goes with its last process, so <c>initdb</c>'s process tree is ended there.
    /// </remarks>
    /// <param name="startedId">The ID of <c>initdb</c>, or of the <c>sudo</c> process that runs it.</param>
    /// <param name="running">The run, which completes once <c>initdb</c> has exited.</param>
    /// <param name="ending">Ends the process that the runner started, with its descendants.</param>
    /// <returns>A task completing once <c>initdb</c> has exited and the segments are removed.</returns>
    private async Task EndInitDbAsync(int startedId, Task running, CancellationTokenSource ending)
    {
        var creators = new HashSet<int>();
        if (!OperatingSystem.IsWindows())
        {
            using var limit = new CancellationTokenSource(s_statusTimeout);
            try
            {
                while (!running.IsCompleted)
                {
                    int[] initDb = _account.Name is null
                        ? [startedId]
                        : await ServerProcessTree.FindCommandAsync(startedId, limit.Token).ConfigureAwait(false);
                    int[] servers = initDb.Length == 0
                        ? []
                        : await ServerProcessTree.FindDescendantsAsync(initDb[0], limit.Token).ConfigureAwait(false);
                    if (servers.Length > 0)
                    {
                        creators.UnionWith(servers);
                        await _account.SignalAsync("KILL", servers).ConfigureAwait(false);
                    }

                    await Task.WhenAny(running, Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token)).ConfigureAwait(false);
                    limit.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
                // initdb went on running once its servers had exited, so it is ended itself below.
            }
        }

        await ending.CancelAsync().ConfigureAwait(false);
        await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await SharedMemorySegments.RemoveAsync(_account, creators).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <c>pg_ctl start</c> on the data directory and waits until the server accepts connections.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting and ends <c>pg_ctl</c>.</param>
    /// <returns>A task completing when the server is ready.</returns>
    private Task StartServerAsync(CancellationToken cancellationToken) => StartServerAsync(mayStop: false, cancellationToken);

    /// <summary>
    /// Runs <c>pg_ctl start</c> on the data directory and waits until the server accepts connections.
    /// </summary>
    /// <param name="mayStop">
    /// Whether the server may stop on its own before it accepts connections, as at a recovery target whose action is
    /// <c>shutdown</c>, so a failed wait is left for the caller to judge.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting and ends <c>pg_ctl</c>.</param>
    /// <returns>A task completing when the server is ready, or has exited when it may stop.</returns>
    private async Task StartServerAsync(bool mayStop, CancellationToken cancellationToken)
    {
        // pg_ctl's own wait outlasts the start's budget and the wait for postmaster.pid that follows it, so pg_ctl stays
        // the postmaster's parent until a stop can find the server or the start has ended it.
        TimeSpan limit = _useValgrind ? _options.StartupTimeout + TimeSpan.FromMinutes(1) : _options.StartupTimeout;
        string wait = GetTimeoutSeconds(limit + _options.ShutdownTimeout + s_statusTimeout);
        string[] startupArguments = ["start", "-D", DataDirectory, "-l", _log.NativeFilePath, "-w", "-t", wait];
        IReadOnlyDictionary<string, string?> startupEnvironment = CreateServerEnvironment();
        if (OperatingSystem.IsWindows())
        {
            // Command-line configuration takes effect before loading configuration files,
            // retaining startup errors as well as the service token's Event Log routing.
            startupArguments = [.. startupArguments, "-o", "-c event_source=" + _log.EventSource];
        }
        else if (_useValgrind)
        {
            // pg_ctl inserts -D before -o arguments, so PGDATA names the data directory and Valgrind receives its own
            // options before the shell-quoted PostgreSQL executable, as pgrx's USE_VALGRIND wrapper arranges.
            string? suppressions = await Installation.GetValgrindSuppressionsPathAsync(cancellationToken).ConfigureAwait(false);
            string executable = ShellQuote(Path.Join(Installation.BinDirectory, "postgres"));
            startupArguments =
            [
                "start", "-l", _log.NativeFilePath, "-w", "-t", wait,
                "-p", "valgrind", "-o",
                "--tool=memcheck --leak-check=no --gen-suppressions=all --time-stamp=yes " +
                "--error-markers=VALGRINDERROR-BEGIN,VALGRINDERROR-END --trace-children=yes " +
                (suppressions is null ? string.Empty : ShellQuote("--suppressions=" + suppressions) + " ") + executable,
            ];
            var environment = new Dictionary<string, string?>(startupEnvironment) { ["PGDATA"] = DataDirectory };
            if (!environment.ContainsKey("DOTNET_GCRegionRange") && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_GCRegionRange")))
            {
                // Memcheck shares a bounded address space with its client; the runtime's default reservation can exceed it.
                environment["DOTNET_GCRegionRange"] = "800000000";
            }

            startupEnvironment = environment;
        }

        cancellationToken.ThrowIfCancellationRequested();
        (long Process, long StartTime)? previous = ReadPostmasterIdentity();
        long startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        StoppedPortHold? stoppedPort = TakeHeldPort(Port);
        using (stoppedPort)
        {
            stoppedPort?.ShareWithServer();
            // The postmaster is pg_ctl's child and outlives it, so cancellation ends pg_ctl alone and a stop or disposal
            // shuts the server down. Killing a server that has created its System V shared memory segment would leave
            // the segment behind, and macOS allows only 32 of them by default.
            using var ending = new CancellationTokenSource();
            int pgCtlId = 0;
            DateTime pgCtlStart = default;
            Task<ProcessResult> starting = _account.RunAsync(
                Installation.PgCtlPath,
                startupArguments,
                startupEnvironment,
                ending.Token,
                captureOutput: !OperatingSystem.IsWindows(),
                terminateProcessTree: false,
                started: process => (pgCtlId, pgCtlStart) = (process.Id, OperatingSystem.IsWindows() ? process.StartTime : default),
                ipcNamespace: _options.Checkpointable);
            ProcessResult result;
            try
            {
                result = await starting.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A stop or disposal finds the server through postmaster.pid, so pg_ctl ends only once the new
                // postmaster has written it or pg_ctl has seen the postmaster exit. A server that has not written it
                // within ShutdownTimeout is ended.
                using (var waiting = new CancellationTokenSource(_options.ShutdownTimeout, _options.TimeProvider))
                {
                    if (!await WaitForPostmasterAsync(starting, previous, startedAt, waiting.Token).ConfigureAwait(false))
                    {
                        await EndStartingServerAsync(pgCtlId, pgCtlStart, previous, startedAt).ConfigureAwait(false);
                    }
                }

                await ending.CancelAsync().ConfigureAwait(false);
                if (await Task.WhenAny(starting, Task.Delay(s_statusTimeout, CancellationToken.None)).ConfigureAwait(false) != starting)
                {
                    throw new InvalidOperationException($"pg_ctl did not exit within {s_statusTimeout.TotalSeconds} seconds of being ended.");
                }

                throw;
            }

            if (!mayStop)
            {
                result.EnsureSuccess(Installation.PgCtlPath, startupArguments);
            }
        }
    }

    /// <summary>
    /// Waits until <c>postmaster.pid</c> names a postmaster that started after a start began, until <c>pg_ctl</c> has
    /// exited, which it does once that postmaster is ready or has exited, or until a limit passes.
    /// </summary>
    /// <remarks>
    /// As in <c>pg_ctl</c>, a file counts as the new postmaster's when it records a start time no earlier than two
    /// seconds before the start began. A file that a killed server left also differs from the one read before the
    /// start, because the new postmaster records its own process ID and start time.
    /// </remarks>
    /// <param name="starting">The running <c>pg_ctl start</c>.</param>
    /// <param name="previous">The process ID and start time that the file recorded before the start, if any.</param>
    /// <param name="startedAt">The start's Unix time in seconds.</param>
    /// <param name="limit">Ends the wait.</param>
    /// <returns>True once the server can be found or has exited, or false when the limit passed first.</returns>
    private async Task<bool> WaitForPostmasterAsync(
        Task starting, (long Process, long StartTime)? previous, long startedAt, CancellationToken limit)
    {
        while (!starting.IsCompleted)
        {
            if (ReadPostmasterIdentity() is { } identity && IsNewPostmaster(identity, previous, startedAt))
            {
                return true;
            }

            if (limit.IsCancellationRequested)
            {
                return false;
            }

            await Task.WhenAny(starting, Task.Delay(TimeSpan.FromMilliseconds(20), limit)).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Ends a starting server that has not written <c>postmaster.pid</c>, unless the server writes the file before it can
    /// be stopped.
    /// </summary>
    /// <remarks>
    /// PostgreSQL writes <c>postmaster.pid</c> before it creates shared memory, so a server ended without the file
    /// leaves no segment behind. On Linux and macOS the server's processes are first stopped, and the file is checked
    /// once more while none of them can run. A server that wrote it in between is continued, and a stop or disposal
    /// shuts it down. <c>pg_ctl</c> goes on running and exits once it sees an ended server exit. Windows frees a
    /// server's shared memory with its last process, so there <c>pg_ctl</c>'s process tree is ended at once.
    /// </remarks>
    /// <param name="pgCtlId">
    /// The ID of the process that runs <c>pg_ctl start</c>, which is <c>sudo</c> for another account.
    /// </param>
    /// <param name="pgCtlStart">
    /// When that process started on Windows, which tells it from a later process given the same ID.
    /// </param>
    /// <param name="previous">The process ID and start time that the file recorded before the start, if any.</param>
    /// <param name="startedAt">The start's Unix time in seconds.</param>
    /// <returns>A task completing once the server has been ended or continued.</returns>
    private async Task EndStartingServerAsync(int pgCtlId, DateTime pgCtlStart, (long Process, long StartTime)? previous, long startedAt)
    {
        if (OperatingSystem.IsWindows())
        {
            using Process? pgCtl = OpenStartedProcess(pgCtlId, pgCtlStart);
            pgCtl?.Kill(entireProcessTree: true);
            return;
        }

        // An empty list means that pg_ctl exited on its own, once its server had.
        int[] processes = await ServerProcessTree.FindServerAsync(pgCtlId, s_statusTimeout).ConfigureAwait(false);
        await EndUnlessWrittenAsync(processes, () => HasNewPostmasterFile(previous, startedAt)).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a process that a runner started on Windows with a handle of its own. The runner disposes its process object
    /// as soon as the process exits, which can be partway through ending its tree, and the handle keeps Windows from
    /// giving the ID to another process.
    /// </summary>
    /// <param name="id">The process ID.</param>
    /// <param name="startTime">When the process started, which tells it from a later process given the same ID.</param>
    /// <returns>The process, owned by the caller, or null once it has exited.</returns>
    private static Process? OpenStartedProcess(int id, DateTime startTime)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(id);
        }
        catch (ArgumentException)
        {
            return null;
        }

        try
        {
            _ = process.SafeHandle;
            if (process.StartTime == startTime)
            {
                return process;
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited before its handle was opened.
        }

        process.Dispose();
        return null;
    }

    /// <summary>
    /// Stops a starting server's processes on Linux or macOS and checks whether the server has written
    /// <c>postmaster.pid</c> while none of them can run, then continues them if it has and kills them if it has not.
    /// </summary>
    /// <param name="processes">
    /// The server's processes, which this process did not start, or none when no server remains.
    /// </param>
    /// <param name="written">Tells whether the server has written the file.</param>
    /// <returns>A task completing once the processes have been continued or have exited.</returns>
    private async Task EndUnlessWrittenAsync(int[] processes, Func<bool> written)
    {
        if (processes.Length == 0)
        {
            return;
        }

        await _account.SignalAsync("STOP", processes).ConfigureAwait(false);
        bool wrote = true;
        try
        {
            await ServerProcessTree.WaitUntilStoppedAsync(processes, s_statusTimeout).ConfigureAwait(false);
            wrote = written();
        }
        finally
        {
            await _account.SignalAsync(wrote ? "CONT" : "KILL", processes).ConfigureAwait(false);
        }

        if (!wrote)
        {
            await ServerProcessTree.WaitUntilExitedAsync(processes, s_statusTimeout).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells whether <c>postmaster.pid</c> names a postmaster that started since a start began, or is a file without its
    /// lines. PostgreSQL writes a new file's lines in one write, so such a file is one the new postmaster has just
    /// created.
    /// </summary>
    /// <param name="previous">The process ID and start time that the file recorded before the start, if any.</param>
    /// <param name="startedAt">The start's Unix time in seconds.</param>
    /// <returns>Whether a new postmaster has written the file.</returns>
    private bool HasNewPostmasterFile((long Process, long StartTime)? previous, long startedAt)
        => ReadPostmasterIdentity() is { } identity
            ? IsNewPostmaster(identity, previous, startedAt)
            : _account.Exists(Path.Join(DataDirectory, "postmaster.pid"));

    /// <summary>
    /// Tells whether <c>postmaster.pid</c> names a postmaster that a start began.
    /// </summary>
    private static bool IsNewPostmaster((long Process, long StartTime) identity, (long Process, long StartTime)? previous, long startedAt)
        => identity != previous && identity.StartTime >= startedAt - 2;

    /// <summary>
    /// Reads the postmaster process ID and start time from the first and third lines of <c>postmaster.pid</c>.
    /// </summary>
    /// <returns>The recorded identity, or null while the file is missing or incomplete.</returns>
    private (long Process, long StartTime)? ReadPostmasterIdentity()
    {
        string text;
        try
        {
            text = _account.ReadFile(Path.Join(DataDirectory, "postmaster.pid"));
        }
        catch (IOException)
        {
            // The postmaster removes the file as it exits.
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // Windows refuses to open a file that is being deleted, as a postmaster deletes one a killed server left.
            return null;
        }

        string[] lines = text.Split('\n');
        return lines.Length >= 3 &&
            long.TryParse(lines[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long process) &&
            long.TryParse(lines[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long startTime)
                ? (process, startTime)
                : null;
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(string database, string sessionName, CancellationToken cancellationToken)
    {
        lock (_shutdownLock)
        {
            ObjectDisposedException.ThrowIf(_shutdownTask is not null, this);
        }

        NpgsqlConnectionStringBuilder builder = CreateConnectionStringBuilder();
        builder.Database = database;
        builder.ApplicationName = sessionName;
        for (int attempt = 1; ; attempt++)
        {
            var connection = new NpgsqlConnection(builder.ConnectionString);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return connection;
            }
            catch (NpgsqlException error) when (attempt < MaximumConnectionAttempts && MayBeTornControlFileRead(error))
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                if (!FindNewTornControlFileRead())
                {
                    throw;
                }
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            BeforeConnectionRetry?.Invoke();
        }
    }

    /// <summary>
    /// Runs before a connection attempt that replaces a backend which read a partial <c>pg_control</c>.
    /// </summary>
    internal Action? BeforeConnectionRetry
    {
        get;
        set;
    }

    /// <summary>
    /// Reports whether a connection failure can come from a backend that read a partial <c>pg_control</c>, which
    /// usually exits before it can report anything to the client.
    /// </summary>
    private static bool MayBeTornControlFileRead(NpgsqlException error)
        => error is not PostgresException postgres || postgres.MessageText == "incorrect checksum in control file";

    /// <summary>
    /// Reports whether the server log shows a partial <c>pg_control</c> read that no earlier check found.
    /// </summary>
    private bool FindNewTornControlFileRead()
    {
        string log = ReadServerLog();
        int reads = 0;
        int index = log.IndexOf(TornControlFileRead, StringComparison.Ordinal);
        while (index >= 0)
        {
            reads++;
            index = log.IndexOf(TornControlFileRead, index + TornControlFileRead.Length, StringComparison.Ordinal);
        }

        lock (_tornControlFileReadLock)
        {
            if (reads <= _tornControlFileReads)
            {
                return false;
            }

            _tornControlFileReads = reads;
            return true;
        }
    }

    /// <summary>
    /// Stops the server running in this cluster's data directory, if <c>postmaster.pid</c> names one, with a fast
    /// shutdown and then an immediate one, within <see cref="PostgresTestClusterOptions.ShutdownTimeout"/>.
    /// </summary>
    private async Task StopServerIfRunningAsync()
    {
        using var timeout = new CancellationTokenSource(_options.ShutdownTimeout);
        // A status check reads postmaster.pid and returns at once, so it gets its own allowance; a short shutdown
        // timeout on a slow host must not cancel the check before pg_ctl has even started.
        using var probe = new CancellationTokenSource(s_statusTimeout);
        ProcessResult status = await _account.RunAsync(
            Installation.PgCtlPath, ["status", "-D", DataDirectory], _environment, probe.Token).ConfigureAwait(false);
        if (status.ExitCode == 0)
        {
            TimeSpan fastDuration = TimeSpan.FromTicks(Math.Min(
                _options.ShutdownTimeout.Ticks / 2,
                TimeSpan.FromSeconds(5).Ticks));
            using var fastTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            fastTimeout.CancelAfter(fastDuration);
            ProcessResult? fast = null;
            try
            {
                fast = await _account.RunAsync(
                    Installation.PgCtlPath,
                    ["stop", "-D", DataDirectory, "-m", "fast", "-w", "-t", GetTimeoutSeconds(fastDuration)],
                    _environment,
                    fastTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
            {
                // The fast stop used up its share of the timeout, so an immediate stop follows.
            }

            if (fast?.ExitCode != 0)
            {
                string[] immediateArguments =
                [
                    "stop", "-D", DataDirectory, "-m", "immediate", "-w", "-t", GetTimeoutSeconds(_options.ShutdownTimeout),
                ];
                ProcessResult immediate = await _account.RunAsync(
                    Installation.PgCtlPath,
                    immediateArguments,
                    _environment,
                    timeout.Token).ConfigureAwait(false);
                if (immediate.ExitCode != 0)
                {
                    using var stoppedProbe = new CancellationTokenSource(s_statusTimeout);
                    ProcessResult stopped = await _account.RunAsync(
                        Installation.PgCtlPath, ["status", "-D", DataDirectory], _environment, stoppedProbe.Token).ConfigureAwait(false);
                    if (stopped.ExitCode != 3)
                    {
                        immediate.EnsureSuccess(Installation.PgCtlPath, immediateArguments);
                    }
                }
            }
        }
        else if (status.ExitCode != 3)
        {
            status.EnsureSuccess(Installation.PgCtlPath, ["status", "-D", DataDirectory]);
        }
    }

    private async Task ShutdownAsync(Task? transition)
    {
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        if (transition is not null)
        {
            // A stop or start that is still running finishes first, so the server it leaves is stopped below.
            await transition.ConfigureAwait(false);
        }

        ReleaseHeldPort();

        if (_requiresShutdown)
        {
            await StopServerIfRunningAsync().ConfigureAwait(false);
            await WaitForServerLogReleaseAsync().ConfigureAwait(false);
        }

        _requiresShutdown = false;
        var failures = new List<Exception>();
        try
        {
            _ = ReadServerLog();
        }
        // codeql[cs/catch-of-all-exceptions] Every cleanup step still runs, and all of their failures are reported together.
        catch (Exception error)
        {
            failures.Add(error);
        }

        RemoveWalJunction(failures);
        DeleteOwnedDirectory(DataDirectory, failures);
        if (WalDirectory is not null)
        {
            DeleteOwnedDirectory(WalDirectory, failures);
        }

        if (_account.Name is not null)
        {
            DeleteOwnedDirectory(DataDirectory + ".log", failures);
        }

        if (SocketDirectory is not null)
        {
            DeleteOwnedDirectory(SocketDirectory, failures);
        }

        ReleaseArchive(ref _archive, failures);
        ReleaseArchive(ref _restoreArchive, failures);
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("PostgreSQL stopped, but diagnostic collection or owned-directory cleanup failed.", failures);
        }
    }

    /// <summary>
    /// Waits until no process holds the server's stderr log. On Windows, pg_ctl starts the server through <c>cmd.exe</c>,
    /// which redirects its output to the log, and <c>pg_ctl stop -w</c> returns once the postmaster removes its PID file,
    /// which can be before the postmaster and its <c>cmd.exe</c> have exited and closed the log. Reading or deleting the
    /// log in that interval fails with a sharing violation.
    /// </summary>
    private async Task WaitForServerLogReleaseAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        long deadline = Environment.TickCount64 + (long)_options.ShutdownTimeout.TotalMilliseconds;
        while (true)
        {
            try
            {
                using var exclusive = new FileStream(_log.NativeFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Reading and deleting the log report the process that still holds it.
                return;
            }
        }
    }

    /// <summary>
    /// Removes the junction that <c>initdb --waldir</c> makes <c>pg_wal</c> on Windows, so that deleting the data directory
    /// leaves the write-ahead log's directory for its own deletion. A recursive delete unmounts a junction as if it were a
    /// volume mount point, which fails. On Unix <c>pg_wal</c> is a symbolic link, which deletion removes without following.
    /// </summary>
    /// <param name="failures">Receives a failure to remove the junction.</param>
    private void RemoveWalJunction(List<Exception> failures)
    {
        if (WalDirectory is null || !OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var junction = new DirectoryInfo(Path.Join(DataDirectory, "pg_wal"));
            if (junction.Exists && junction.LinkTarget is not null)
            {
                junction.Delete();
            }
        }
        // codeql[cs/catch-of-all-exceptions] Every cleanup step still runs, and all of their failures are reported together.
        catch (Exception error)
        {
            failures.Add(error);
        }
    }

    /// <summary>
    /// Removes one stopped invocation's directory while allowing its other owned resources to be reclaimed.
    /// </summary>
    /// <param name="path">The invocation's data or socket directory, or another account's native server log.</param>
    /// <param name="failures">Receives original cleanup exceptions without replacing diagnostic failures.</param>
    private void DeleteOwnedDirectory(string path, List<Exception> failures)
    {
        try
        {
            _account.DeleteDirectory(path);
        }
        // codeql[cs/catch-of-all-exceptions] Every cleanup step still runs, and all of their failures are reported together.
        catch (Exception error)
        {
            failures.Add(error);
        }
    }

    /// <summary>
    /// Releases this cluster's use of a WAL archive once, deleting it when no other cluster or backup uses it.
    /// </summary>
    /// <param name="archive">The field that holds the archive, cleared so a retried shutdown releases it only once.</param>
    /// <param name="failures">Receives a deletion failure.</param>
    private static void ReleaseArchive(ref WalArchive? archive, List<Exception> failures)
    {
        try
        {
            Interlocked.Exchange(ref archive, null)?.Release();
        }
        // codeql[cs/catch-of-all-exceptions] Every cleanup step still runs, and all of their failures are reported together.
        catch (Exception error)
        {
            failures.Add(error);
        }
    }

    private void OnProcessExit(object? sender, EventArgs arguments)
    {
        try
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        // codeql[cs/catch-of-all-exceptions] An exception in a process exit handler would end the process, so the failure is printed instead.
        catch (Exception error)
        {
            Console.Error.WriteLine($"PostgreSQL cleanup failed for '{DataDirectory}': {error}");
        }
    }

    /// <summary>
    /// Selects the session's own lines and the postmaster's report about its backend, with that report's details.
    /// </summary>
    /// <param name="sessionName">The session's application name.</param>
    /// <param name="backend">The session's backend process ID, or zero when it never connected.</param>
    /// <returns>The selected log lines.</returns>
    private string ReadSessionLog(string sessionName, int backend)
    {
        string marker = $"[{sessionName}]: ";
        string? report = backend == 0 ? null : $"(PID {backend})";
        string? reporter = null;
        var result = new StringBuilder();
        bool include = false;
        foreach (string line in ReadServerLog().Split('\n'))
        {
            if (line.StartsWith('['))
            {
                // log_line_prefix is '[%m] [%p] [%c] [%a]: ', so the second field is the writing process.
                int process = line.IndexOf("] [", StringComparison.Ordinal);
                int processEnd = process < 0 ? -1 : line.IndexOf(']', process + 3);
                string? writer = processEnd < 0 ? null : line[(process + 3)..processEnd];
                int prefixEnd = line.IndexOf("]: ", StringComparison.Ordinal);
                string message = prefixEnd < 0 ? string.Empty : line[(prefixEnd + 3)..];
                bool detail = message.StartsWith("DETAIL:", StringComparison.Ordinal) || message.StartsWith("HINT:", StringComparison.Ordinal);
                if (report is not null && line.Contains(report, StringComparison.Ordinal))
                {
                    reporter = writer;
                    include = true;
                }
                else
                {
                    include = line.Contains(marker, StringComparison.Ordinal) || (detail && reporter is not null && writer == reporter);
                    reporter = detail ? reporter : null;
                }
            }

            if (include)
            {
                result.AppendLine(line);
            }
        }

        return result.ToString();
    }

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <summary>
    /// Rejects a missing rule or one that would continue onto another line of <c>pg_hba.conf</c>: one with a line break,
    /// or, from PostgreSQL 14, one that ends with a backslash.
    /// </summary>
    /// <param name="rules">The configured rules, or null.</param>
    internal static void ValidateHostBasedAuthentication(IReadOnlyList<string>? rules)
    {
        if (rules is null)
        {
            return;
        }

        for (int index = 0; index < rules.Count; index++)
        {
            string? rule = rules[index];
            if (rule is null || rule.Contains('\r', StringComparison.Ordinal) || rule.Contains('\n', StringComparison.Ordinal) ||
                rule.EndsWith('\\'))
            {
                throw new ArgumentException(
                    $"HostBasedAuthentication line {index + 1} must be one line of pg_hba.conf, without a line break or a trailing backslash.",
                    nameof(rules));
            }
        }
    }

    /// <summary>
    /// Writes <c>pg_hba.conf</c> with the harness's line first: the superuser from the server's address with its SCRAM
    /// password, for every database and physical replication.
    /// </summary>
    /// <param name="rules">The lines that follow.</param>
    /// <returns>The file's text.</returns>
    private string CreateHostBasedAuthentication(IReadOnlyList<string> rules)
    {
        var text = new StringBuilder();
        text.AppendLine("# Written by Ankus.Testing. The first line keeps the harness's superuser connections working.");
        string user = "\"" + _options.UserName.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        text.AppendLine(CultureInfo.InvariantCulture, $"host all,replication {user} {ServerAddress}/32 scram-sha-256");
        foreach (string rule in rules)
        {
            text.AppendLine(rule);
        }

        return text.ToString();
    }

    /// <summary>
    /// Creates the libpq password file line that matches only this server's address and port and its superuser, for
    /// every database.
    /// </summary>
    /// <param name="port">The server's port.</param>
    /// <param name="userName">The superuser's name.</param>
    /// <param name="password">The superuser's password.</param>
    /// <returns>The file's text.</returns>
    private static string CreatePasswordFile(int port, string userName, string password)
        => string.Join(':', ServerAddress, port.ToString(CultureInfo.InvariantCulture), "*", EscapePasswordFileField(userName),
            EscapePasswordFileField(password)) + "\n";

    /// <summary>
    /// Escapes a password file field, where a backslash makes the next character literal, including a colon.
    /// </summary>
    /// <param name="value">The field's value.</param>
    /// <returns>The escaped field.</returns>
    private static string EscapePasswordFileField(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(":", "\\:", StringComparison.Ordinal);

    private bool HasPortCollision(string log)
        => log.Contains("could not bind IPv4 address \"127.0.0.1\":", StringComparison.Ordinal) &&
            log.Contains($"Is another postmaster already running on port {Port}?", StringComparison.Ordinal) &&
            log.Contains("could not create any TCP/IP sockets", StringComparison.Ordinal);

    /// <summary>
    /// Quotes a value for <c>postgresql.conf</c>, where a backslash escapes the next character and a quote doubles.
    /// </summary>
    internal static string QuoteSetting(string value)
        => $"'{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal)}'";

    /// <summary>
    /// Quotes a word for the POSIX shell that <c>pg_ctl</c> starts the server through.
    /// </summary>
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string GetTimeoutSeconds(TimeSpan timeout)
        => Math.Ceiling(timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);

    private static int GetConnectionTimeoutSeconds(TimeSpan timeout)
        => (int)Math.Clamp(Math.Ceiling(timeout.TotalSeconds), 1, int.MaxValue);
}
