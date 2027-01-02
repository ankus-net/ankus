using System.Globalization;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Checkpoints a running server with CRIU and reverts to the checkpoint, and ends both at CRIU's hold points.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterCheckpointTests(TestContext context)
{
    private const long VolumeSize = 64 * 1024 * 1024;

    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A revert brings back the checkpointed server under the same postmaster start, with the rows and write-ahead log
    /// position of the checkpoint, and closes the connections made before it. A connection stays open across the
    /// checkpoint itself. The reverted server takes new work, a checkpoint can be reverted to again, also from a stopped
    /// cluster, and disposal removes the checkpoint and leaves no process of the server's namespaces.
    /// </summary>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    /// <param name="walApart">Whether the server keeps its write-ahead log on a volume apart from its data directory.</param>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false, false, DisplayName = "this account")]
    [DataRow(false, true, DisplayName = "this account, log apart")]
    [DataRow(true, false, DisplayName = "another account")]
    [DataRow(true, true, DisplayName = "another account, log apart")]
    public async Task RevertsBringBackTheCheckpointedServer(bool otherAccount, bool walApart)
    {
        CancellationToken token = context.CancellationToken;
        await RequireCheckpointsAsync(token);
        string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using PostgresTestVolume? volume = walApart ? await IntegrationEnvironment.CreateVolumeAsync(VolumeSize, token) : null;
        string dataBase = account is null ? defaults.DataDirectoryBase : await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        try
        {
            PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
            {
                Installation = defaults.Installation,
                DataDirectoryBase = dataBase,
                WalDirectoryBase = volume?.Path,
                LogDirectory = defaults.LogDirectory,
                StartupTimeout = defaults.StartupTimeout,
                RunAs = account,
                Checkpointable = true,
            }, token);
            string[] restored;
            await using (cluster)
            {
                await ExecuteAsync(cluster, "CREATE TABLE kept (value integer); INSERT INTO kept VALUES (1)", token);
                DateTime started = await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token);
                await using NpgsqlConnection held = await cluster.OpenConnectionAsync(token);
                PostgresTestProcessCheckpoint checkpoint = await cluster.CheckpointAsync(token);
                await using (checkpoint)
                {
                    Assert.AreEqual(1, await ScalarAsync<int>(held, "SELECT 1", token), "The checkpoint closed a connection.");
                    string checkpointed = await ScalarAsync<string>(cluster, "SELECT pg_current_wal_lsn()::text", token);
                    await ExecuteAsync(cluster, "INSERT INTO kept VALUES (2); SELECT pg_switch_wal(); INSERT INTO kept VALUES (3)", token);
                    string written = await ScalarAsync<string>(cluster, "SELECT pg_current_wal_lsn()::text", token);
                    string[] running = await ListNamespaceAsync(checkpoint.PostmasterProcessId, token);
                    await cluster.RevertAsync(checkpoint, token);
                    Assert.IsEmpty(ListAlive(running), "The old server's processes remain.");
                    restored = await ListNamespaceAsync(checkpoint.PostmasterProcessId, token);
                    Assert.IsNotEmpty(restored);
                    await Assert.ThrowsAsync<NpgsqlException>(() => ScalarAsync<int>(held, "SELECT 1", token));
                    Assert.AreEqual(started, await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token));
                    Assert.AreEqual(1L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
                    Assert.IsTrue(await ScalarAsync<bool>(cluster, $"SELECT pg_current_wal_lsn() < '{written}'::pg_lsn", token),
                        $"The log went on past {written}.");
                    Assert.IsTrue(await ScalarAsync<bool>(cluster, $"SELECT pg_current_wal_lsn() >= '{checkpointed}'::pg_lsn", token));
                    await ExecuteAsync(cluster, "INSERT INTO kept VALUES (4); SELECT pg_switch_wal(); INSERT INTO kept VALUES (5)", token);
                    Assert.AreEqual(3L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
                    await cluster.StopAsync(cancellationToken: token);
                    await cluster.RevertAsync(checkpoint, token);
                    Assert.AreEqual(started, await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token));
                    Assert.AreEqual(1L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
                    await cluster.StopAsync(cancellationToken: token);
                    await cluster.StartAsync(token);
                    Assert.AreEqual(1L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
                }

                Assert.IsFalse(Directory.Exists(checkpoint.Directory));
                Assert.IsEmpty(ListBeside(cluster));
            }

            Assert.IsEmpty(ListAlive(restored), "The reverted server's processes remain.");
            Assert.IsFalse(Directory.Exists(cluster.DataDirectory));
            if (volume is not null)
            {
                Assert.IsEmpty(Directory.GetFileSystemEntries(volume.Path).Where(static entry => Path.GetFileName(entry) != "lost+found"));
            }
        }
        finally
        {
            if (account is not null)
            {
                await IntegrationEnvironment.DeleteAccountDirectoryAsync(account, dataBase);
            }
        }
    }

    /// <summary>
    /// A checkpoint that is canceled, or whose <c>ShutdownTimeout</c> passes, while CRIU holds the server frozen waits for
    /// CRIU, and fails once the test releases it. No CRIU process or checkpoint file remains, and the server goes on with
    /// the same start and connections and takes new work.
    /// </summary>
    /// <param name="timeOut">Whether the checkpoint runs out of time, or is canceled.</param>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false, false, DisplayName = "canceled, this account")]
    [DataRow(true, false, DisplayName = "timed out, this account")]
    [DataRow(false, true, DisplayName = "canceled, another account")]
    [DataRow(true, true, DisplayName = "timed out, another account")]
    public async Task CheckpointsEndedWhileCriuRunsLetItFinish(bool timeOut, bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        await RequireCheckpointsAsync(token);
        await using ConfigurationGate gate = await ConfigurationGate.CreateAsync(token);
        await using HeldCluster held = await HeldCluster.StartAsync(otherAccount, gate.FilePath, revertGate: null, token);
        PostgresTestCluster cluster = held.Cluster;
        DateTime started = await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token);
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<PostgresTestProcessCheckpoint> checkpointing = cluster.CheckpointAsync(canceling.Token);
        await gate.WaitForServerAsync(checkpointing, token);
        await EndAsync(held.Clock, canceling, timeOut);
        Task finished = await Task.WhenAny(checkpointing, Task.Delay(TimeSpan.FromSeconds(2), token));
        Assert.AreNotSame(checkpointing, finished, "The checkpoint returned while CRIU was still running.");
        gate.Release();
        if (timeOut)
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => checkpointing.WaitAsync(s_limit, token));
            Assert.AreEqual($"The checkpoint exceeded ShutdownTimeout ({held.Options.ShutdownTimeout}).", error.Message);
            Assert.IsInstanceOfType<OperationCanceledException>(error.InnerException);
        }
        else
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => checkpointing.WaitAsync(s_limit, token));
            Assert.IsFalse(token.IsCancellationRequested);
        }

        await AssertNoCriuAsync(cluster, token);
        Assert.IsEmpty(ListBeside(cluster));
        Assert.AreEqual(started, await ScalarAsync<DateTime>(connection, "SELECT pg_postmaster_start_time()", token));
        await ExecuteAsync(cluster, "INSERT INTO kept VALUES (2)", token);
        Assert.AreEqual(2L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
    }

    /// <summary>
    /// A checkpoint whose CRIU never finishes kills it once <c>ShutdownTimeout</c> has passed a second time, and fails
    /// with the timeout, whose cause reports CRIU. No CRIU process or checkpoint file remains, and the server, which
    /// CRIU no longer holds, goes on and takes new work.
    /// </summary>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false, DisplayName = "this account")]
    [DataRow(true, DisplayName = "another account")]
    public async Task CheckpointsWhoseCriuNeverFinishesKillIt(bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        await RequireCheckpointsAsync(token);
        await using ConfigurationGate gate = await ConfigurationGate.CreateAsync(token);
        await using HeldCluster held = await HeldCluster.StartAsync(otherAccount, gate.FilePath, revertGate: null, token);
        PostgresTestCluster cluster = held.Cluster;
        DateTime started = await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token);
        Task<PostgresTestProcessCheckpoint> checkpointing = cluster.CheckpointAsync(token);
        await gate.WaitForServerAsync(checkpointing, token);
        Assert.AreEqual(1, held.Clock.Expire());
        await ExpireUntilEndedAsync(held.Clock, checkpointing, token);
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => checkpointing.WaitAsync(s_limit, token));
        Assert.AreEqual($"The checkpoint exceeded ShutdownTimeout ({held.Options.ShutdownTimeout}).", error.Message);
        Assert.IsInstanceOfType<InvalidOperationException>(error.InnerException);
        Assert.StartsWith($"criu did not finish within ShutdownTimeout ({held.Options.ShutdownTimeout})", error.InnerException.Message);
        await AssertNoCriuAsync(cluster, token);
        Assert.IsEmpty(ListBeside(cluster));
        Assert.AreEqual(started, await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token));
        await ExecuteAsync(cluster, "INSERT INTO kept VALUES (2)", token);
        Assert.AreEqual(2L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
    }

    /// <summary>
    /// A revert that is canceled, or whose <c>StartupTimeout</c> passes, while CRIU holds the restored processes before
    /// letting them run waits for CRIU, and fails once the test releases it. The restored server is killed again, no
    /// process of the old or restored server's namespace or of CRIU remains, nothing is left beside the data directory,
    /// and the cluster starts from the checkpoint's files with the checkpoint's rows.
    /// </summary>
    /// <param name="timeOut">Whether the revert runs out of time, or is canceled.</param>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false, false, DisplayName = "canceled, this account")]
    [DataRow(true, false, DisplayName = "timed out, this account")]
    [DataRow(false, true, DisplayName = "canceled, another account")]
    [DataRow(true, true, DisplayName = "timed out, another account")]
    public async Task RevertsEndedWhileCriuRestoresLetItFinish(bool timeOut, bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        await RequireCheckpointsAsync(token);
        await using ConfigurationGate gate = await ConfigurationGate.CreateAsync(token);
        await using HeldCluster held = await HeldCluster.StartAsync(otherAccount, checkpointGate: null, gate.FilePath, token);
        PostgresTestCluster cluster = held.Cluster;
        await using PostgresTestProcessCheckpoint checkpoint = await cluster.CheckpointAsync(token);
        string[] running = await ListNamespaceAsync(checkpoint.PostmasterProcessId, token);
        await ExecuteAsync(cluster, "INSERT INTO kept VALUES (2)", token);
        using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task reverting = cluster.RevertAsync(checkpoint, canceling.Token);
        await gate.WaitForServerAsync(reverting, token);
        string[] restored = await ListNamespaceAsync(checkpoint.PostmasterProcessId, token);
        Assert.IsNotEmpty(restored);
        Assert.IsEmpty(running.Intersect(restored));
        await EndAsync(held.Clock, canceling, timeOut);
        Task finished = await Task.WhenAny(reverting, Task.Delay(TimeSpan.FromSeconds(2), token));
        Assert.AreNotSame(reverting, finished, "The revert returned while CRIU was still running.");
        gate.Release();
        if (timeOut)
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => reverting.WaitAsync(s_limit, token));
            Assert.StartsWith($"The revert exceeded StartupTimeout ({held.Options.StartupTimeout}).", error.Message);
            Assert.IsInstanceOfType<OperationCanceledException>(error.InnerException);
        }
        else
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => reverting.WaitAsync(s_limit, token));
            Assert.IsFalse(token.IsCancellationRequested);
        }

        await AssertRevertEndedAsync(cluster, checkpoint, running, restored, token);
    }

    /// <summary>
    /// A revert whose CRIU never finishes restoring kills it with the processes it restored once
    /// <c>ShutdownTimeout</c> has passed after <c>StartupTimeout</c>, and fails with the timeout, whose cause reports
    /// CRIU. No process of the old or restored server's namespace or of CRIU remains, nothing is left beside the data
    /// directory, and the cluster starts from the checkpoint's files with the checkpoint's rows.
    /// </summary>
    /// <param name="otherAccount">Whether another account runs the server.</param>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(false, DisplayName = "this account")]
    [DataRow(true, DisplayName = "another account")]
    public async Task RevertsWhoseCriuNeverFinishesKillIt(bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        await RequireCheckpointsAsync(token);
        await using ConfigurationGate gate = await ConfigurationGate.CreateAsync(token);
        await using HeldCluster held = await HeldCluster.StartAsync(otherAccount, checkpointGate: null, gate.FilePath, token);
        PostgresTestCluster cluster = held.Cluster;
        await using PostgresTestProcessCheckpoint checkpoint = await cluster.CheckpointAsync(token);
        string[] running = await ListNamespaceAsync(checkpoint.PostmasterProcessId, token);
        await ExecuteAsync(cluster, "INSERT INTO kept VALUES (2)", token);
        Task reverting = cluster.RevertAsync(checkpoint, token);
        await gate.WaitForServerAsync(reverting, token);
        string[] restored = await ListNamespaceAsync(checkpoint.PostmasterProcessId, token);
        Assert.IsNotEmpty(restored);
        Assert.AreEqual(1, held.Clock.Expire());
        await ExpireUntilEndedAsync(held.Clock, reverting, token);
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => reverting.WaitAsync(s_limit, token));
        Assert.StartsWith($"The revert exceeded StartupTimeout ({held.Options.StartupTimeout}).", error.Message);
        Assert.IsInstanceOfType<InvalidOperationException>(error.InnerException);
        Assert.StartsWith($"criu did not finish within ShutdownTimeout ({held.Options.ShutdownTimeout})", error.InnerException.Message);
        await AssertRevertEndedAsync(cluster, checkpoint, running, restored, token);
    }

    /// <summary>
    /// A revert canceled before it copies the checkpoint's files leaves the running server and its rows alone, and
    /// nothing beside the data directory.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task RevertsCanceledBeforeTheCopyLeaveTheServer()
    {
        CancellationToken token = context.CancellationToken;
        await RequireCheckpointsAsync(token);
        await using HeldCluster held = await HeldCluster.StartAsync(otherAccount: false, checkpointGate: null, revertGate: null, token);
        PostgresTestCluster cluster = held.Cluster;
        await using PostgresTestProcessCheckpoint checkpoint = await cluster.CheckpointAsync(token);
        await ExecuteAsync(cluster, "INSERT INTO kept VALUES (2)", token);
        DateTime started = await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => cluster.RevertAsync(checkpoint, new CancellationToken(canceled: true)));
        Assert.AreEqual(started, await ScalarAsync<DateTime>(cluster, "SELECT pg_postmaster_start_time()", token));
        Assert.AreEqual(2L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
        Assert.AreSequenceEqual([Path.GetFileName(checkpoint.Directory)], ListBeside(cluster));
    }

    /// <summary>
    /// Checkpoints need a checkpointable cluster whose server runs, and a revert takes only a live checkpoint of the
    /// same cluster.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task CheckpointsAreValidated()
    {
        CancellationToken token = context.CancellationToken;
        await RequireCheckpointsAsync(token);
        InvalidOperationException plain = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => PostgresFixture.Cluster.CheckpointAsync(token));
        Assert.AreEqual("Start the cluster with Checkpointable to checkpoint its server.", plain.Message);
        await using HeldCluster first = await HeldCluster.StartAsync(otherAccount: false, checkpointGate: null, revertGate: null, token);
        await using HeldCluster second = await HeldCluster.StartAsync(otherAccount: false, checkpointGate: null, revertGate: null, token);
        PostgresTestProcessCheckpoint checkpoint = await first.Cluster.CheckpointAsync(token);
        ArgumentException other = await Assert.ThrowsExactlyAsync<ArgumentException>(() => second.Cluster.RevertAsync(checkpoint, token));
        Assert.StartsWith("The checkpoint belongs to another cluster.", other.Message);
        await checkpoint.DisposeAsync();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => first.Cluster.RevertAsync(checkpoint, token));
        await first.Cluster.StopAsync(cancellationToken: token);
        InvalidOperationException stopped = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first.Cluster.CheckpointAsync(token));
        Assert.AreEqual("The cluster's server is not running.", stopped.Message);
        Assert.IsEmpty(ListBeside(first.Cluster));
    }

    /// <summary>
    /// Only Linux has CRIU and IPC namespaces, so a checkpointable cluster does not start elsewhere, and a checkpoint
    /// is refused.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Windows)]
    public async Task CheckpointsNeedLinux()
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        PlatformNotSupportedException start = await Assert.ThrowsExactlyAsync<PlatformNotSupportedException>(() => PostgresTestCluster.StartAsync(
            new PostgresTestClusterOptions { Installation = defaults.Installation, DataDirectoryBase = defaults.DataDirectoryBase, Checkpointable = true },
            token));
        Assert.AreEqual("Checkpoints need CRIU and IPC namespaces, which only Linux has.", start.Message);
        await Assert.ThrowsExactlyAsync<PlatformNotSupportedException>(() => PostgresFixture.Cluster.CheckpointAsync(token));
    }

    /// <summary>
    /// Skips a test on a host where root cannot run CRIU through passwordless <c>sudo</c>, or where the kernel lacks what
    /// CRIU needs, as in an unprivileged container.
    /// </summary>
    private static async Task RequireCheckpointsAsync(CancellationToken token)
    {
        ProcessResult check = await ProcessRunner.RunAsync("sudo", ["-n", "--", "criu", "check"], new Dictionary<string, string?>(), token,
            workingDirectory: "/");
        if (check.ExitCode != 0)
        {
            Assert.Inconclusive("Checkpoints need CRIU, which root runs through passwordless sudo: " +
                (check.StandardOutput + check.StandardError).Trim());
        }
    }

    /// <summary>
    /// Cancels an operation, or expires its budget on the cluster's clock.
    /// </summary>
    private static async Task EndAsync(ManualTimeProvider clock, CancellationTokenSource canceling, bool timeOut)
    {
        if (timeOut)
        {
            Assert.AreEqual(1, clock.Expire());
        }
        else
        {
            await canceling.CancelAsync();
        }
    }

    /// <summary>
    /// Checks what an ended revert leaves: no process of either namespace or of CRIU, nothing beside the data directory
    /// but the checkpoint, and a stopped cluster that starts with the checkpoint's rows.
    /// </summary>
    private static async Task AssertRevertEndedAsync(PostgresTestCluster cluster, PostgresTestProcessCheckpoint checkpoint, string[] running,
        string[] restored, CancellationToken token)
    {
        Assert.IsEmpty(ListAlive(running), "The old server's processes remain.");
        Assert.IsEmpty(ListAlive(restored), "The restored server's processes remain.");
        await AssertNoCriuAsync(cluster, token);
        Assert.AreSequenceEqual([Path.GetFileName(checkpoint.Directory)], ListBeside(cluster));
        await cluster.StartAsync(token);
        Assert.AreEqual(1L, await ScalarAsync<long>(cluster, "SELECT count(*) FROM kept", token));
    }

    /// <summary>
    /// Expires the clock until an operation ends, which fires the wait for CRIU that follows its end once that wait begins.
    /// </summary>
    private static async Task ExpireUntilEndedAsync(ManualTimeProvider clock, Task operation, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(s_limit);
        while (!operation.IsCompleted && clock.Expire() == 0)
        {
            await Task.WhenAny(operation, Task.Delay(20, limit.Token));
            limit.Token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Lists the entries beside a cluster's data directory that share its name, such as checkpoints and copies. The
    /// log that another account's server writes beside it belongs to the cluster and is left out.
    /// </summary>
    private static string[] ListBeside(PostgresTestCluster cluster)
    {
        string prefix = Path.GetFileName(cluster.DataDirectory) + ".";
        return
        [
            .. Directory.GetFileSystemEntries(Path.GetDirectoryName(cluster.DataDirectory)!).Select(static entry => Path.GetFileName(entry))
                .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name != prefix + "log"),
        ];
    }

    /// <summary>
    /// Checks that no CRIU process works on the cluster's data directory or its checkpoints.
    /// </summary>
    private static async Task AssertNoCriuAsync(PostgresTestCluster cluster, CancellationToken token)
    {
        ProcessResult listing = await ProcessRunner.RunAsync("ps", ["-A", "-ww", "-o", "pid=", "-o", "args="], new Dictionary<string, string?>(), token);
        listing.EnsureSuccess("ps", ["-A", "-ww", "-o", "pid=", "-o", "args="]);
        string[] criu =
        [
            .. listing.StandardOutput.Split('\n').Where(line => line.Contains("criu", StringComparison.Ordinal) &&
                line.Contains(cluster.DataDirectory, StringComparison.Ordinal)),
        ];
        Assert.IsEmpty(criu, string.Join('\n', criu));
    }

    /// <summary>
    /// Lists the processes in a process's IPC namespace, as root, each as its ID and its start time since boot. The
    /// kernel can give a new namespace the number of one that has gone, and a restored process has the ID of the one it
    /// replaces, so the start time tells them apart.
    /// </summary>
    private static async Task<string[]> ListNamespaceAsync(int process, CancellationToken token)
    {
        const string Script = """
            ns=$(readlink "/proc/$1/ns/ipc") || exit 1
            for p in /proc/[0-9]*; do
                if [ "$(readlink "$p/ns/ipc" 2>/dev/null)" = "$ns" ]; then
                    stat=$(cat "$p/stat" 2>/dev/null) && echo "${p#/proc/} $(echo "${stat##*) }" | cut -d ' ' -f 20)"
                fi
            done
            """;
        string[] arguments = ["-n", "--", "/bin/sh", "-c", Script, "sh", process.ToString(CultureInfo.InvariantCulture)];
        ProcessResult listed = await ProcessRunner.RunAsync("sudo", arguments, new Dictionary<string, string?>(), token, workingDirectory: "/");
        listed.EnsureSuccess("sudo", arguments);
        return listed.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Lists the processes from <see cref="ListNamespaceAsync"/> that still run with the same start time.
    /// </summary>
    private static string[] ListAlive(string[] processes) => [.. processes.Where(static entry => ReadStartTime(entry.Split(' ')[0]) == entry.Split(' ')[1])];

    /// <summary>
    /// Reads a process's start time since boot from <c>/proc</c>, the 22nd field of its <c>stat</c>, or null once it has exited.
    /// </summary>
    private static string? ReadStartTime(string process)
    {
        string stat;
        try
        {
            stat = File.ReadAllText("/proc/" + process + "/stat");
        }
        catch (IOException)
        {
            return null;
        }

        // The command name in parentheses can hold spaces, so fields are counted after it; the state is the third.
        string[] fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return fields[19];
    }

    private static async Task ExecuteAsync(PostgresTestCluster cluster, string sql, CancellationToken token)
    {
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<T> ScalarAsync<T>(PostgresTestCluster cluster, string sql, CancellationToken token)
    {
        await using NpgsqlConnection connection = await cluster.OpenConnectionAsync(token);
        return await ScalarAsync<T>(connection, sql, token);
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>
    /// A checkpointable cluster with a row, a clock that the test expires, and the gates that hold CRIU.
    /// </summary>
    private sealed class HeldCluster : IAsyncDisposable
    {
        private readonly string? _account;

        private readonly string _dataBase;

        private HeldCluster(PostgresTestCluster cluster, PostgresTestClusterOptions options, ManualTimeProvider clock, string? account,
            string dataBase)
        {
            Cluster = cluster;
            Options = options;
            Clock = clock;
            _account = account;
            _dataBase = dataBase;
        }

        internal PostgresTestCluster Cluster { get; }

        internal PostgresTestClusterOptions Options { get; }

        internal ManualTimeProvider Clock { get; }

        internal static async Task<HeldCluster> StartAsync(bool otherAccount, string? checkpointGate, string? revertGate, CancellationToken token)
        {
            string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
            PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
            string dataBase = account is null
                ? Directory.CreateTempSubdirectory("ankus-checkpoint-").FullName
                : await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
            var clock = new ManualTimeProvider();
            var options = new PostgresTestClusterOptions
            {
                Installation = defaults.Installation,
                DataDirectoryBase = dataBase,
                LogDirectory = defaults.LogDirectory,
                StartupTimeout = defaults.StartupTimeout,
                TimeProvider = clock,
                RunAs = account,
                Checkpointable = true,
                CheckpointGate = checkpointGate,
                RevertGate = revertGate,
            };
            PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(options, token);
            await ExecuteAsync(cluster, "CREATE TABLE kept (value integer); INSERT INTO kept VALUES (1)", token);
            return new HeldCluster(cluster, options, clock, account, dataBase);
        }

        public async ValueTask DisposeAsync()
        {
            await Cluster.DisposeAsync();
            if (_account is null)
            {
                Directory.Delete(_dataBase, recursive: true);
            }
            else
            {
                await IntegrationEnvironment.DeleteAccountDirectoryAsync(_account, _dataBase);
            }
        }
    }
}
