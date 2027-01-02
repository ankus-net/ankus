using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Ankus.PgConfig;

namespace Ankus.Testing;

/// <summary>
/// Configures one isolated PostgreSQL test-cluster invocation.
/// </summary>
public sealed class PostgresTestClusterOptions
{
    /// <summary>
    /// Gets or sets the configured PostgreSQL installation used by the cluster, or null to choose one by
    /// <see cref="PostgresMajor"/> or <see cref="PgConfigPath"/>.
    /// </summary>
    /// <remarks>
    /// Under <c>ankus test</c>, an installation of a major other than the run's selection is rejected as a likely mistake.
    /// Choose a cluster's PostgreSQL with <see cref="PostgresMajor"/> or <see cref="PgConfigPath"/> to run another major
    /// on purpose.
    /// </remarks>
    public PostgresInstallation? Installation
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the PostgreSQL major version, from 13 through 19, that serves the cluster when <see cref="Installation"/> is
    /// null, so one test run can start clusters of several majors.
    /// </summary>
    /// <remarks>
    /// When <see cref="PgConfigPath"/> is also set, it must report this major. Otherwise the run's own selection serves the
    /// cluster when it is this major, as <c>ankus test --pg</c> or <c>AnkusPgConfigPath</c> chose it, and discovery
    /// finds an installed one when it is another. Discovery looks in <c>ankus init</c>'s managed home first, then on
    /// <c>PATH</c> and in the platform's usual locations, and reports a missing major as
    /// <see cref="System.IO.FileNotFoundException"/>.
    /// </remarks>
    public int? PostgresMajor
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the <c>pg_config</c> of the installation that serves the cluster when <see cref="Installation"/> is null.
    /// </summary>
    /// <remarks>
    /// The installation may be another major than the run's selection, so one test run can start clusters of several
    /// majors.
    /// </remarks>
    public string? PgConfigPath
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the <c>pg_hba.conf</c> lines that follow the harness's own line, or null to keep the <c>trust</c> rules that
    /// <c>initdb</c> writes.
    /// </summary>
    /// <remarks>
    /// When set, the cluster's superuser gets a random password, <see cref="PostgresTestCluster.Password"/>, and the
    /// first line accepts that superuser from <c>127.0.0.1</c> with <c>scram-sha-256</c>, for physical replication
    /// too. That line keeps the harness's connections working and lets the server's own backends connect, since a
    /// password file in the data directory gives them the password for this server alone. PostgreSQL uses the first
    /// line that matches a connection's type, database, role and address, so these lines never apply to the superuser
    /// connecting over loopback TCP, and a connection no line matches is rejected. An empty list rejects every
    /// connection except the superuser's. Lines must not contain line breaks or end with a backslash, which from
    /// PostgreSQL 14 continues a line onto the next. As
    /// <c>initdb --auth-host=scram-sha-256</c> does, this sets <c>password_encryption</c> to <c>scram-sha-256</c>,
    /// which is already the default after PostgreSQL 13.
    /// </remarks>
    public IReadOnlyList<string>? HostBasedAuthentication
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the certificate authority whose server certificate the cluster serves TLS with, or null to leave TLS off.
    /// </summary>
    /// <remarks>
    /// The server certificate is valid for <c>127.0.0.1</c>, where the cluster listens, so a client that trusts
    /// <see cref="PostgresTestCertificateAuthority.CertificatePath"/> can connect with <c>sslmode=verify-full</c>. The
    /// server also verifies client certificates against the authority, which <c>cert</c> lines in
    /// <see cref="HostBasedAuthentication"/> use. The cluster copies the files it needs into its data directory, and its
    /// private key there is readable only by the server's account. The PostgreSQL installation must be built with
    /// OpenSSL, or startup fails and its log reports that SSL is not supported.
    /// </remarks>
    public PostgresTestCertificateAuthority? CertificateAuthority
    {
        get;
        init;
    }

    /// <summary>
    /// Gets whether the server archives each finished WAL segment into <see cref="PostgresTestCluster.WalArchiveDirectory"/>,
    /// as PostgreSQL's TAP clusters do with <c>has_archiving</c>.
    /// </summary>
    /// <remarks>
    /// This sets <c>archive_mode = on</c> and an <c>archive_command</c> that copies each segment into a directory beside
    /// the data directory, with <c>cp</c> on Unix and <c>copy</c> on Windows. A cluster started in archive recovery or
    /// as a standby from this cluster's backups, copies and standbys reads the archive with <c>restore_command</c>, so
    /// recovery can reach WAL written after the backup. The archive has only finished segments, so call
    /// <c>pg_switch_wal()</c> and wait for <c>pg_stat_archiver</c> to report it before restoring to a later target. Such
    /// clusters and upgraded ones archive into archives of their own.
    /// </remarks>
    public bool ArchiveWal
    {
        get;
        init;
    }

    /// <summary>
    /// Gets whether the installation was chosen for this cluster alone, so the run's selection does not constrain it.
    /// </summary>
    internal bool ChosenInstallation
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the exact TCP port, from 1 through 65535, or null to reserve an automatic port.
    /// A requested port never changes silently when it is occupied.
    /// </summary>
    /// <remarks>
    /// A stopped cluster binds its port without listening. A cluster started on that port takes the binding over and
    /// takes the stopped cluster's place, which can start again after the new one is disposed.
    /// </remarks>
    public int? Port
    {
        get;
        init;
    }

    /// <summary>
    /// Gets or sets the base directory under which per-invocation PGDATA directories
    /// are created. The ankus test command uses its own invocation directory beneath --pgdata when supplied,
    /// or temporary storage otherwise, so it can clean up aborted hosts.
    /// </summary>
    public string DataDirectoryBase
    {
        get;
        init;
    }
        = Path.Join(Directory.GetCurrentDirectory(), "artifacts", "test-pgdata");

    /// <summary>
    /// Gets or sets a base directory under which each cluster keeps its write-ahead log apart from its data directory,
    /// or null to keep the log in the data directory's <c>pg_wal</c>.
    /// </summary>
    /// <remarks>
    /// <c>initdb --waldir</c> creates the cluster's own directory beneath this one, and <c>pg_wal</c> links to it, as a
    /// symbolic link on Unix and a junction on Windows. Disposal removes the link and the directory. A test can put the
    /// base on a small file system, such as a <see cref="PostgresTestVolume"/>, to fill the disk that holds the log
    /// and leave the data directory's disk alone.
    /// </remarks>
    public string? WalDirectoryBase
    {
        get;
        init;
    }

    /// <summary>
    /// Gets whether the cluster's server runs in an IPC namespace of its own, so that
    /// <see cref="PostgresTestCluster.CheckpointAsync(CancellationToken)"/> can checkpoint it with CRIU. Only Linux has IPC
    /// namespaces and CRIU.
    /// </summary>
    /// <remarks>
    /// Root creates the namespace through passwordless <c>sudo</c> for each start, and the server then runs as its own
    /// account. CRIU checkpoints System V shared memory only in a namespace of its own, and the server's dynamic shared
    /// memory uses System V segments, with <c>dynamic_shared_memory_type = sysv</c>, so that a checkpoint holds it too.
    /// The namespace's segments go away with its last process, so a server that is killed leaves none behind.
    /// </remarks>
    public bool Checkpointable
    {
        get;
        init;
    }

    /// <summary>
    /// Gets a FIFO that a checkpoint reads to its end while CRIU holds the server frozen, before the data directory is
    /// copied, or null. Tests hold a checkpoint there.
    /// </summary>
    internal string? CheckpointGate
    {
        get;
        init;
    }

    /// <summary>
    /// Gets a FIFO that a revert reads to its end once CRIU has restored the server's processes and before it lets them
    /// run, or null. Tests hold a revert there.
    /// </summary>
    internal string? RevertGate
    {
        get;
        init;
    }

    /// <summary>
    /// Gets or sets the architecture-independent PostgreSQL data directory supplied
    /// to <c>initdb -L</c>.
    /// </summary>
    public string? SharedDirectory
    {
        get;
        init;
    }

    /// <summary>
    /// Gets or sets the database created for extension tests.
    /// </summary>
    public string DatabaseName
    {
        get;
        init;
    } = "ankus_tests";

    /// <summary>
    /// Gets the bootstrap database superuser name, independent of the operating system account name. The default,
    /// <c>postgres</c>, matches the clusters <c>ankus start</c> creates, PostgreSQL's installers and its official
    /// container image.
    /// </summary>
    public string UserName
    {
        get;
        init;
    } = "postgres";

    /// <summary>
    /// Gets the Unix account that owns the cluster's data and runs its server through <c>sudo -u</c>, or null to use the
    /// account running the tests.
    /// </summary>
    /// <remarks>
    /// This corresponds to <c>cargo pgrx test --runas</c>; <c>ankus test --runas</c> selects it for every cluster in the
    /// run. The account creates the data and socket directories and runs <c>initdb</c> and <c>pg_ctl</c>, so it must be
    /// able to create directories in <see cref="DataDirectoryBase"/> and read the installation and extension files.
    /// The server log is read back through <c>sudo</c> into <see cref="LogDirectory"/>. Windows does not support another
    /// account.
    /// </remarks>
    public string? RunAs
    {
        get;
        init;
    }

    /// <summary>
    /// Gets whether the server runs under Valgrind's Memcheck tool.
    /// </summary>
    /// <remarks>
    /// This corresponds to pgrx's <c>USE_VALGRIND</c> and <c>ankus test --valgrind</c>. Valgrind must be on <c>PATH</c>, and
    /// Windows is not supported. Memory errors appear in the server log between <c>VALGRINDERROR-BEGIN</c> and
    /// <c>VALGRINDERROR-END</c> markers. Startup gets an extra minute beyond <see cref="StartupTimeout"/>.
    /// </remarks>
    public bool UseValgrind
    {
        get;
        init;
    }

    /// <summary>
    /// Gets the directory where server logs remain available after cluster shutdown.
    /// </summary>
    /// <remarks>
    /// A server log stays for seven days after its last write. The first cluster a process starts in the directory
    /// removes older server logs and extension build logs that the test fixtures named; other files are left alone.
    /// </remarks>
    public string LogDirectory
    {
        get;
        init;
    }
        = Path.Join(Directory.GetCurrentDirectory(), "artifacts", "test-logs");

    /// <summary>
    /// Gets additional settings appended to <c>postgresql.auto.conf</c> after the
    /// harness defaults, allowing extension settings to override them.
    /// </summary>
    /// <remarks>
    /// The harness defaults include <c>fsync = off</c>, as PostgreSQL's own test clusters use; supply
    /// <c>fsync = on</c> to test behavior that depends on it.
    /// </remarks>
    public IReadOnlyList<string> PostgreSqlConfiguration
    {
        get;
        init;
    } = [];

    /// <summary>
    /// Gets environment variables added to every PostgreSQL process invocation.
    /// </summary>
    public IReadOnlyDictionary<string, string?> ProcessEnvironment
    {
        get;
        init;
    }
        = new Dictionary<string, string?>();

    /// <summary>
    /// Gets the maximum time allowed for initialization, server readiness and creation of the test database.
    /// </summary>
    /// <remarks>
    /// The default is 180 seconds, the default timeout of PostgreSQL's own TAP test framework
    /// (<c>PG_TEST_TIMEOUT_DEFAULT</c>), because these steps share one budget on hosts whose disks may be busy.
    /// <see cref="PostgresTestCluster.StartAsync(CancellationToken)"/> gives a restart the same time. A startup that runs
    /// out of time fails with <see cref="InvalidOperationException"/> and the server log.
    /// </remarks>
    public TimeSpan StartupTimeout
    {
        get;
        init;
    } = TimeSpan.FromSeconds(180);

    /// <summary>
    /// Gets the clock that measures <see cref="StartupTimeout"/> and the wait after it for the server to write
    /// <c>postmaster.pid</c>, which tests replace to end either at a chosen moment.
    /// </summary>
    internal TimeProvider TimeProvider
    {
        get;
        init;
    } = TimeProvider.System;

    /// <summary>
    /// Copies these settings for a cluster that another installation serves, such as the result of an upgrade.
    /// </summary>
    /// <param name="installation">The installation that serves the new cluster.</param>
    /// <param name="configuration">The new cluster's <c>postgresql.conf</c> settings.</param>
    /// <param name="dataDirectoryBase">The parent of the new cluster's data directory.</param>
    /// <param name="sharedDirectory">The directory that the new cluster's <c>initdb -L</c> reads, or null for the installation's.</param>
    /// <returns>
    /// The new cluster's settings, with the same users, rules, TLS, logs, write-ahead log base, checkpoints, timeouts and
    /// environment.
    /// </returns>
    internal PostgresTestClusterOptions ForInstallation(PostgresInstallation installation, IReadOnlyList<string> configuration,
        string dataDirectoryBase, string? sharedDirectory = null) => new()
    {
        Installation = installation,
        SharedDirectory = sharedDirectory,
        WalDirectoryBase = WalDirectoryBase,
        Checkpointable = Checkpointable,
        ChosenInstallation = true,
        HostBasedAuthentication = HostBasedAuthentication,
        CertificateAuthority = CertificateAuthority,
        ArchiveWal = ArchiveWal,
        DataDirectoryBase = dataDirectoryBase,
        DatabaseName = DatabaseName,
        UserName = UserName,
        RunAs = RunAs,
        UseValgrind = UseValgrind,
        LogDirectory = LogDirectory,
        PostgreSqlConfiguration = configuration,
        ProcessEnvironment = ProcessEnvironment,
        StartupTimeout = StartupTimeout,
        TimeProvider = TimeProvider,
        ShutdownTimeout = ShutdownTimeout,
    };

    /// <summary>
    /// Gets the independent timeout used for shutdown, even when a test's cancellation token has been canceled.
    /// </summary>
    /// <remarks>
    /// It bounds the server's stop, and how long a start that times out or is canceled waits for its server to write
    /// <c>postmaster.pid</c> before ending it. Checking whether the server is still running has its own allowance.
    /// </remarks>
    public TimeSpan ShutdownTimeout
    {
        get;
        init;
    } = TimeSpan.FromSeconds(30);
}
