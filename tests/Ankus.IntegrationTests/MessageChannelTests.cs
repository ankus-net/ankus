using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Passes messages between a backend and the dynamic worker it starts through <c>PgMessageChannel</c>, and wakes
/// processes through <c>PgLatch</c>, in the published <c>ankus_message_channel</c> test extension.
/// </summary>
/// <param name="context">The current cancellation and diagnostic context.</param>
/// <remarks>
/// Every test starts its own workers on one cluster. Each queue holds 1,024 bytes, so most messages pass through in
/// pieces. Waits that the test interrupts are first observed in <c>pg_stat_activity</c>.
/// </remarks>
[TestClass]
public sealed class MessageChannelTests(TestContext context)
{
    private const int Capacity = 1024;

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(60);

    private static PostgresTestCluster? s_cluster;

    /// <summary>
    /// Starts the cluster with room for every test's workers and installs the extension.
    /// </summary>
    /// <param name="context">The class initialization context.</param>
    /// <returns>A task that completes when the extension is installed.</returns>
    [ClassInitialize]
    public static async Task InitializeAsync(TestContext context)
    {
        CancellationToken token = context.CancellationToken;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        PostgresTestClusterOptions options = new()
        {
            Installation = defaults.Installation,
            DataDirectoryBase = defaults.DataDirectoryBase,
            LogDirectory = defaults.LogDirectory,
            StartupTimeout = defaults.StartupTimeout,
            PostgreSqlConfiguration = [.. defaults.PostgreSqlConfiguration, "max_worker_processes = 40", "max_parallel_workers = 0",
                "max_logical_replication_workers = 0"],
        };
        s_cluster = await PostgresTestCluster.StartAsync(options, token);
        await using NpgsqlConnection connection = await s_cluster.OpenConnectionAsync(token);
        await ExecuteAsync(connection, """
            CREATE EXTENSION ankus_message_channel;
            CREATE TABLE channel_release (pid integer);
            CREATE TABLE latch_signals (key text);
            """, token);
    }

    /// <summary>
    /// Stops the cluster after every test.
    /// </summary>
    /// <returns>A task that completes after shutdown.</returns>
    [ClassCleanup]
    public static async Task CleanupAsync()
    {
        if (s_cluster is not null)
        {
            await s_cluster.DisposeAsync();
        }
    }

    private static PostgresTestCluster Cluster => s_cluster ?? throw new InvalidOperationException("The cluster has not started.");

    /// <summary>
    /// Messages from empty to more than a thousand times the queue's size pass intact both ways, and disposing the
    /// backend's channel ends the worker's wait and removes the segment.
    /// </summary>
    [TestMethod]
    public async Task MessagesLargerThanTheQueuePassBothWays()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        long handle = await ScalarAsync<long>(backend, "SELECT channel_handle()", token);
        int[] sizes = [0, 1, 7, 8, 1000, 1015, 1016, 1024, 1025, 4096, 65536, 1048577];
        foreach (int size in sizes)
        {
            byte[] payload = new byte[size];
            new Random(size).NextBytes(payload);
            Assert.AreEqual("Success", await SendAsync(backend, Command('E', payload), null, token));
            Assert.AreEqual(Describe(payload), await ReceiveAsync(backend, null, token), $"echo of {size} bytes");
        }

        // The worker sends a large message of its own while the backend waits to receive it.
        Assert.AreEqual("Success", await SendAsync(backend, Sized('B', 3_000_000), null, token));
        Assert.AreEqual(Describe(Pattern(3_000_000)), await ReceiveAsync(backend, null, token));
        Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT channel_segment_exists({handle})", token));
        await ExecuteAsync(backend, "SELECT channel_close()", token);
        await WaitForLogAsync(worker, "receive Detached", token);
        await WaitForExitAsync(observer, worker, token);
        Assert.IsFalse(await ScalarAsync<bool>(observer, $"SELECT channel_segment_exists({handle})", token));
        PostgresException closed = await Assert.ThrowsExactlyAsync<PostgresException>(() => ReceiveAsync(backend, 0, token));
        Assert.Contains("This backend has no channel.", closed.MessageText);
    }

    /// <summary>
    /// The segment outlives the SQL call that created it and refuses a second peer, and when the backend's session
    /// ends the worker learns of it and the segment is removed.
    /// </summary>
    [TestMethod]
    public async Task SegmentLastsForTheSessionAndRefusesASecondPeer()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker;
        long handle;
        await using (NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token))
        {
            worker = await StartAsync(backend, "serve", token);
            handle = await ScalarAsync<long>(backend, "SELECT channel_handle()", token);
            Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT channel_segment_exists({handle})", token));
            // A reply proves the worker attached, so the observer is the second peer.
            Assert.AreEqual("Success", await SendAsync(backend, Command('E', "before refusal"u8.ToArray()), null, token));
            Assert.AreEqual(Describe("before refusal"u8.ToArray()), await ReceiveAsync(backend, null, token));
            PostgresException second = await Assert.ThrowsExactlyAsync<PostgresException>(
                () => ScalarAsync<bool>(observer, $"SELECT channel_try_attach({handle})", token));
            Assert.AreEqual("another process has already attached to the message channel", second.MessageText);
            Assert.AreEqual(42, await ScalarAsync<int>(observer, "SELECT 42", token));
            Assert.AreEqual("Success", await SendAsync(backend, Command('E', "after refusal"u8.ToArray()), null, token));
            Assert.AreEqual(Describe("after refusal"u8.ToArray()), await ReceiveAsync(backend, null, token));
        }

        await WaitForLogAsync(worker, "receive Detached", token);
        await WaitForExitAsync(observer, worker, token);
        Assert.IsFalse(await ScalarAsync<bool>(observer, $"SELECT channel_segment_exists({handle})", token));
        Assert.IsFalse(await ScalarAsync<bool>(observer, $"SELECT channel_try_attach({handle})", token));
    }

    /// <summary>
    /// A queue below PostgreSQL's minimum size and a worker that does not notify the backend are refused, and the
    /// same session then starts a channel.
    /// </summary>
    [TestMethod]
    public async Task InvalidCapacityAndUnnotifiedWorkersAreRefused()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        PostgresException small = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => ScalarAsync<int>(backend, "SELECT channel_start(8, 'serve')", token));
        Assert.Contains("A message queue needs at least", small.MessageText);
        PostgresException unpaired = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => ScalarAsync<int>(backend, $"SELECT channel_start({Capacity}, 'unpaired')", token));
        Assert.AreEqual("55000", unpaired.SqlState);
        Assert.Contains("must notify this backend", unpaired.MessageText);
        int worker = await StartAsync(backend, "serve", token);
        Assert.AreEqual("Success", await SendAsync(backend, Command('X', []), null, token));
        await WaitForLogAsync(worker, "closed", token);
        Assert.AreEqual("Detached", await ReceiveAsync(backend, null, token));
    }

    /// <summary>
    /// A worker that exits partway through a message leaves the whole message it sent first, and then the backend's
    /// receive reports the detach.
    /// </summary>
    [TestMethod]
    public async Task WorkerThatExitsMidMessageLeavesItsWholeMessages()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        Assert.AreEqual("Success", await SendAsync(backend, Sized('P', 200_000), null, token));
        await WaitForLogAsync(worker, "partial send TimedOut", token);
        await WaitForExitAsync(observer, worker, token);
        Assert.AreEqual(Describe("before-partial"u8.ToArray()), await ReceiveAsync(backend, null, token));
        Assert.AreEqual("Detached", await ReceiveAsync(backend, null, token));
        Assert.AreEqual("Detached", await SendAsync(backend, Command('E', [1]), null, token));
    }

    /// <summary>
    /// A worker that stops without attaching ends the backend's later waits through the worker handle the channel
    /// kept from an earlier SQL call.
    /// </summary>
    [TestMethod]
    public async Task WorkerThatStopsBeforeAttachingEndsWaits()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "leave", token);
        long started = Stopwatch.GetTimestamp();
        Assert.AreEqual("Detached", await ReceiveAsync(backend, null, token));
        Assert.AreEqual("Detached", await SendAsync(backend, Sized('E', 100_000), null, token));
        Assert.IsLessThan(s_deadline, Stopwatch.GetElapsedTime(started));
        if (worker != 0)
        {
            await WaitForLogAsync(worker, "left without attaching", token);
        }
    }

    /// <summary>
    /// When the backend's session ends partway through a message, the worker's receive reports the detach and the
    /// segment is removed after the worker exits.
    /// </summary>
    [TestMethod]
    public async Task BackendThatEndsMidMessageDetachesTheWorker()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker;
        long handle;
        await using (NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token))
        {
            worker = await StartAsync(backend, "serve", token);
            handle = await ScalarAsync<long>(backend, "SELECT channel_handle()", token);
            await HoldAsync(backend, observer, worker, token);
            Assert.AreEqual("TimedOut", await SendAsync(backend, Sized('E', 200_000), 200, token));
        }

        await ReleaseAsync(observer, worker, token);
        await WaitForLogAsync(worker, "receive Detached", token);
        await WaitForExitAsync(observer, worker, token);
        Assert.IsFalse(await ScalarAsync<bool>(observer, $"SELECT channel_segment_exists({handle})", token));
    }

    /// <summary>
    /// Cancelling the worker while it waits to receive, and then while it waits to send, raises cancellation in the
    /// worker, which refuses another message, finishes the interrupted one and keeps serving.
    /// </summary>
    [TestMethod]
    public async Task WorkerRecoversFromCancellationWhileWaiting()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        await WaitForWaitEventAsync(observer, worker, "MessageQueueReceive", token);
        Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT pg_cancel_backend({worker})", token));
        Assert.AreEqual(Describe("canceled-receive"u8.ToArray()), await ReceiveAsync(backend, null, token));

        Assert.AreEqual("Success", await SendAsync(backend, Sized('B', 500_000), null, token));
        await WaitForWaitEventAsync(observer, worker, "MessageQueueSend", token);
        Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT pg_cancel_backend({worker})", token));
        Assert.AreEqual(Describe(Pattern(500_000)), await ReceiveAsync(backend, null, token));
        Assert.AreEqual(Describe("canceled-send|refused"u8.ToArray()), await ReceiveAsync(backend, null, token));

        Assert.AreEqual("Success", await SendAsync(backend, Sized('E', 70_000), null, token));
        Assert.AreEqual(Describe(Pattern(70_000)), await ReceiveAsync(backend, null, token));
        Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid = {worker})", token));
    }

    /// <summary>
    /// Terminating the worker while it waits ends the wait with <c>Terminated</c>, and the backend's receive then
    /// reports the detach, discarding a message the worker had partly sent.
    /// </summary>
    /// <param name="sending">Whether the worker waits to send instead of to receive.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkerTerminationEndsItsWait(bool sending)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        if (sending)
        {
            Assert.AreEqual("Success", await SendAsync(backend, Sized('B', 500_000), null, token));
        }

        await WaitForWaitEventAsync(observer, worker, sending ? "MessageQueueSend" : "MessageQueueReceive", token);
        Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT pg_terminate_backend({worker})", token));
        await WaitForLogAsync(worker, sending ? "send Terminated" : "receive Terminated", token);
        Assert.AreEqual("Detached", await ReceiveAsync(backend, null, token));
        await WaitForExitAsync(observer, worker, token);
    }

    /// <summary>
    /// Cancellation and <c>statement_timeout</c> end the backend's waits with PostgreSQL's errors. The same session then
    /// receives, and after an interrupted send it is refused another message and finishes the interrupted one.
    /// </summary>
    /// <param name="sending">Whether the backend waits to send instead of to receive.</param>
    /// <param name="timeout">Whether <c>statement_timeout</c> ends the wait instead of <c>pg_cancel_backend</c>.</param>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task BackendCancellationEndsItsWait(bool sending, bool timeout)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        byte[] message = Sized('E', 300_000);
        if (sending)
        {
            await HoldAsync(backend, observer, worker, token);
        }

        if (timeout)
        {
            await ExecuteAsync(backend, "SET statement_timeout = '300ms'", token);
        }

        Task<string> wait = sending ? SendAsync(backend, message, null, token) : ReceiveAsync(backend, null, token);
        if (!timeout)
        {
            await WaitForWaitEventAsync(observer, backend.ProcessID, sending ? "MessageQueueSend" : "MessageQueueReceive", token);
            Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT pg_cancel_backend({backend.ProcessID})", token));
        }

        PostgresException canceled = await Assert.ThrowsExactlyAsync<PostgresException>(() => wait);
        Assert.AreEqual(PostgresErrorCodes.QueryCanceled, canceled.SqlState);
        Assert.AreEqual(timeout ? "canceling statement due to statement timeout" : "canceling statement due to user request",
            canceled.MessageText);
        await ExecuteAsync(backend, "RESET statement_timeout", token);
        if (sending)
        {
            PostgresException refused = await Assert.ThrowsExactlyAsync<PostgresException>(
                () => SendAsync(backend, Command('E', [1, 2, 3]), null, token));
            Assert.Contains("send the same message again", refused.MessageText);
            await ReleaseAsync(observer, worker, token);
            Assert.AreEqual("Success", await SendAsync(backend, message, null, token));
            Assert.AreEqual(Describe(Pattern(300_000)), await ReceiveAsync(backend, null, token));
        }
        else
        {
            Assert.AreEqual("Success", await SendAsync(backend, Sized('E', 300_000), null, token));
            Assert.AreEqual(Describe(Pattern(300_000)), await ReceiveAsync(backend, null, token));
        }
    }

    /// <summary>
    /// Terminating the backend while it waits ends its session, and the worker's receive reports the detach.
    /// </summary>
    /// <param name="sending">Whether the backend waits to send instead of to receive.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BackendTerminationEndsItsWait(bool sending)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker;
        long handle;
        await using (NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token))
        {
            int process = backend.ProcessID;
            worker = await StartAsync(backend, "serve", token);
            handle = await ScalarAsync<long>(backend, "SELECT channel_handle()", token);
            // The worker must have attached, or the segment goes with the backend and the worker finds no channel.
            if (sending)
            {
                await HoldAsync(backend, observer, worker, token);
            }
            else
            {
                await WaitForWaitEventAsync(observer, worker, "MessageQueueReceive", token);
            }

            Task<string> wait = sending ? SendAsync(backend, Sized('E', 300_000), null, token) : ReceiveAsync(backend, null, token);
            await WaitForWaitEventAsync(observer, process, sending ? "MessageQueueSend" : "MessageQueueReceive", token);
            Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT pg_terminate_backend({process})", token));
            await Assert.ThrowsAsync<NpgsqlException>(() => wait);
            await WaitForExitAsync(observer, process, token);
        }

        if (sending)
        {
            await ReleaseAsync(observer, worker, token);
        }

        await WaitForLogAsync(worker, "receive Detached", token);
        await WaitForExitAsync(observer, worker, token);
        Assert.IsFalse(await ScalarAsync<bool>(observer, $"SELECT channel_segment_exists({handle})", token));
    }

    /// <summary>
    /// Timeouts end sends and receives with <c>TimedOut</c>; after a send times out partway through a message, another
    /// message is refused and the same one finishes.
    /// </summary>
    [TestMethod]
    public async Task TimeoutsEndWaits()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        // The worker sets this backend's latch as it attaches, before its first wait to receive, and a zero wait then
        // clears that wakeup.
        await WaitForWaitEventAsync(observer, worker, "MessageQueueReceive", token);
        _ = await ScalarAsync<bool>(backend, "SELECT latch_wait(0)", token);
        Assert.AreEqual("TimedOut", await ReceiveAsync(backend, 0, token));
        long started = Stopwatch.GetTimestamp();
        Assert.AreEqual("TimedOut", await ReceiveAsync(backend, 300, token));
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300), Stopwatch.GetElapsedTime(started));

        await HoldAsync(backend, observer, worker, token);
        byte[] message = Sized('E', 100_000);
        Assert.AreEqual("TimedOut", await SendAsync(backend, message, 0, token));
        Assert.AreEqual("TimedOut", await SendAsync(backend, message, 300, token));
        PostgresException refused = await Assert.ThrowsExactlyAsync<PostgresException>(
            () => SendAsync(backend, Sized('E', 100_001), 300, token));
        Assert.Contains("send the same message again", refused.MessageText);
        await ReleaseAsync(observer, worker, token);
        Assert.AreEqual("Success", await SendAsync(backend, message, null, token));
        Assert.AreEqual(Describe(Pattern(100_000)), await ReceiveAsync(backend, null, token));
    }

    /// <summary>
    /// Setting a backend's latch from another session ends its receive with <c>Woken</c>, which consumes the wakeup, and
    /// the channel then carries messages as before. A send keeps waiting through a wakeup.
    /// </summary>
    [TestMethod]
    public async Task LatchWakesABackendWaitingToReceive()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection waker = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        // A reply proves the worker attached, so its attachment no longer sets this backend's latch.
        Assert.AreEqual("Success", await SendAsync(backend, Command('E', [7]), null, token));
        Assert.AreEqual(Describe([7]), await ReceiveAsync(backend, null, token));
        // The echo may have left this backend's latch set, and a zero wait clears it.
        _ = await ScalarAsync<bool>(backend, "SELECT latch_wait(0)", token);

        long started = Stopwatch.GetTimestamp();
        Task<string> receive = ScalarAsync<string>(backend, "SELECT channel_receive_once(30000)", token);
        await WaitForWaitEventAsync(waker, backend.ProcessID, "MessageQueueReceive", token);
        Assert.IsTrue(await ScalarAsync<bool>(waker, $"SELECT latch_set({backend.ProcessID})", token));
        Assert.AreEqual("Woken", await receive);
        Assert.IsLessThan(TimeSpan.FromSeconds(30), Stopwatch.GetElapsedTime(started));
        Assert.AreEqual("TimedOut", await ScalarAsync<string>(backend, "SELECT channel_receive_once(300)", token));
        Assert.AreEqual("Success", await SendAsync(backend, Command('E', [8]), null, token));
        Assert.AreEqual(Describe([8]), await ReceiveAsync(backend, null, token));

        await HoldAsync(backend, waker, worker, token);
        byte[] message = Sized('E', 100_000);
        started = Stopwatch.GetTimestamp();
        Task<string> send = SendAsync(backend, message, 2000, token);
        await WaitForWaitEventAsync(waker, backend.ProcessID, "MessageQueueSend", token);
        Assert.IsTrue(await ScalarAsync<bool>(waker, $"SELECT latch_set({backend.ProcessID})", token));
        Assert.AreEqual("TimedOut", await send);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(2000), Stopwatch.GetElapsedTime(started));
        await ReleaseAsync(waker, worker, token);
        Assert.AreEqual("Success", await SendAsync(backend, message, null, token));
        Assert.AreEqual(Describe(Pattern(100_000)), await ReceiveAsync(backend, null, token));
    }

    /// <summary>
    /// Another session records a signal and sets the backend's latch while the worker's echo arrives, all while the
    /// backend's process is paused in its receive. The receive returns the echo and clears the wakeup, and the backend
    /// sees the signal because it checks before every receive. A wakeup of PostgreSQL's own before the pause only adds
    /// a <c>Woken</c> receive first.
    /// </summary>
    [TestMethod]
    public async Task WakeupThatComesWithAMessageIsSeenAfterTheReceive()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int process = backend.ProcessID;
        int worker = await StartAsync(backend, "serve", token);
        await HoldAsync(backend, observer, worker, token);
        // The held worker reads and echoes this once it is released, and until then nothing sets the backend's latch.
        Assert.AreEqual("Success", await SendAsync(backend, Command('E', [9]), null, token));
        _ = await ScalarAsync<bool>(backend, "SELECT latch_wait(0)", token);
        string key = Guid.NewGuid().ToString("N");
        Task<string> receive = ScalarAsync<string>(backend, $"SELECT channel_receive_until_signal('{key}')", token);
        await WaitForWaitEventAsync(observer, process, "MessageQueueReceive", token);
        BackendProcess.Pause(process);
        try
        {
            await ExecuteAsync(observer, $"INSERT INTO latch_signals VALUES ('{key}')", token);
            Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT latch_set({process})", token));
            await ReleaseAsync(observer, worker, token);
            // The worker waits to receive again only after it has sent the echo.
            await WaitForWaitEventAsync(observer, worker, "MessageQueueReceive", token);
        }
        finally
        {
            BackendProcess.Resume(process);
        }

        string trace = await receive.WaitAsync(s_deadline, token);
        while (trace.StartsWith("Woken;", StringComparison.Ordinal))
        {
            trace = trace["Woken;".Length..];
        }

        Assert.AreEqual(Describe([9]) + ";latch clear", trace);
    }

    /// <summary>
    /// A wakeup that comes as a timed receive, send or latch wait times out stays set for the next wait. The backend's
    /// process is paused in the wait while another session sets its latch and the timeout passes.
    /// </summary>
    /// <param name="wait">The wait: <c>receive</c>, <c>send</c> or <c>latch</c>.</param>
    /// <param name="waitEvent">The wait event the backend shows while it waits.</param>
    /// <param name="woken">What the wait returns when it sees the latch first.</param>
    /// <remarks>
    /// Linux ends a wait that was stopped and continued with <c>EINTR</c>, and PostgreSQL then reports the timeout that
    /// passed meanwhile, so the wait has not reset the latch. Elsewhere the wait can see the latch first. A wakeup of
    /// PostgreSQL's own before the pause also ends the wait as woken, so Linux tries up to three times.
    /// </remarks>
    [TestMethod]
    [DataRow("receive", "MessageQueueReceive", "Woken|clear")]
    [DataRow("send", "MessageQueueSend", "TimedOut|clear")]
    [DataRow("latch", "Extension", "True|clear")]
    public async Task WakeupAsAWaitTimesOutStaysSet(string wait, string waitEvent, string woken)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await Cluster.OpenConnectionAsync(token);
        int worker = await StartAsync(backend, "serve", token);
        // A reply proves the worker attached and has finished setting this backend's latch.
        Assert.AreEqual("Success", await SendAsync(backend, Command('E', [5]), null, token));
        Assert.AreEqual(Describe([5]), await ReceiveAsync(backend, null, token));
        byte[] message = Sized('E', 100_000);
        if (wait == "send")
        {
            await HoldAsync(backend, observer, worker, token);
        }

        string timedOut = (wait == "latch" ? "False" : "TimedOut") + "|kept";
        string[] outcomes = [timedOut, woken];
        string result = woken;
        for (int attempt = 0; attempt < 3 && result != timedOut; attempt++)
        {
            // A timed-out send leaves part of the message queued, and each attempt passes the same bytes.
            result = await TimedWaitAsync(backend, observer, wait, waitEvent, message, token);
            Assert.Contains(result, outcomes);
            if (!OperatingSystem.IsLinux())
            {
                break;
            }
        }

        if (OperatingSystem.IsLinux())
        {
            Assert.AreEqual(timedOut, result);
        }

        if (wait == "send")
        {
            await ReleaseAsync(observer, worker, token);
            Assert.AreEqual("Success", await SendAsync(backend, message, null, token));
            Assert.AreEqual(Describe(Pattern(100_000)), await ReceiveAsync(backend, null, token));
        }
    }

    /// <summary>
    /// A backend sets another backend's latch by process ID, which wakes that backend's long poll; a poll with nothing to
    /// wake it times out; and cancellation ends a latch wait. A long poll rechecks after every wakeup, because
    /// PostgreSQL also sets latches for its own reasons.
    /// </summary>
    [TestMethod]
    public async Task LatchWakesAnotherBackendByProcessId()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection poller = await Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection waker = await Cluster.OpenConnectionAsync(token);
        string key = Guid.NewGuid().ToString("N");
        Assert.IsFalse(await ScalarAsync<bool>(poller, $"SELECT latch_poll('{key}', 300)", token));

        Task<bool> poll = ScalarAsync<bool>(poller, $"SELECT latch_poll('{key}', 120000)", token);
        await WaitForWaitEventAsync(waker, poller.ProcessID, "Extension", token);
        await ExecuteAsync(waker, $"INSERT INTO latch_signals VALUES ('{key}')", token);
        long woken = Stopwatch.GetTimestamp();
        Assert.IsTrue(await ScalarAsync<bool>(waker, $"SELECT latch_set({poller.ProcessID})", token));
        Assert.IsTrue(await poll);
        Assert.IsLessThan(s_deadline, Stopwatch.GetElapsedTime(woken));
        Assert.IsFalse(await ScalarAsync<bool>(waker, $"SELECT latch_set({int.MaxValue})", token));

        // A wait that returns true has seen one of PostgreSQL's own wakeups, which leaves the latch clear for the next.
        bool polled = true;
        for (int attempt = 0; attempt < 5 && polled; attempt++)
        {
            polled = await ScalarAsync<bool>(poller, "SELECT latch_wait(0)", token);
        }

        Assert.IsFalse(polled);
        Task<bool> wait = ScalarAsync<bool>(poller, $"SELECT latch_poll('{Guid.NewGuid():N}', 120000)", token);
        await WaitForWaitEventAsync(waker, poller.ProcessID, "Extension", token);
        Assert.IsTrue(await ScalarAsync<bool>(waker, $"SELECT pg_cancel_backend({poller.ProcessID})", token));
        PostgresException canceled = await Assert.ThrowsExactlyAsync<PostgresException>(() => wait);
        Assert.AreEqual(PostgresErrorCodes.QueryCanceled, canceled.SqlState);
        Assert.AreEqual(42, await ScalarAsync<int>(poller, "SELECT 42", token));
    }

    /// <summary>
    /// A backend wakes a worker without database access, which PostgreSQL keeps outside its process array, by process
    /// ID.
    /// </summary>
    [TestMethod]
    public async Task LatchWakesAWorkerOutsideTheProcessArray()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection backend = await Cluster.OpenConnectionAsync(token);
        string[] result = (await ScalarAsync<string>(backend, "SELECT latch_wake_worker()", token)).Split('|');
        Assert.AreSequenceEqual(["True", "Stopped"], result[..2]);
        await WaitForLogAsync(int.Parse(result[2], CultureInfo.InvariantCulture), "latch woke", token);
    }

    private static byte[] Command(char command, byte[] payload) => [(byte)command, .. payload];

    private static byte[] Sized(char command, int size)
    {
        if (command == 'E')
        {
            return Command(command, Pattern(size));
        }

        byte[] message = new byte[5];
        message[0] = (byte)command;
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1), size);
        return message;
    }

    // Matches ChannelWorker.Pattern in the extension.
    private static byte[] Pattern(int length)
    {
        byte[] message = new byte[length];
        for (int index = 0; index < message.Length; index++)
        {
            message[index] = (byte)((index * 31) + 7);
        }

        return message;
    }

    private static string Describe(byte[] message)
        => "Success|" + message.Length.ToString(CultureInfo.InvariantCulture) + "|" + Convert.ToHexStringLower(SHA256.HashData(message));

    private static async Task<int> StartAsync(NpgsqlConnection backend, string mode, CancellationToken token)
        => await ScalarAsync<int>(backend, $"SELECT channel_start({Capacity}, '{mode}')", token);

    private static async Task<string> SendAsync(NpgsqlConnection backend, byte[] message, int? timeout, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT channel_send(@message, @timeout)", backend);
        command.Parameters.AddWithValue("message", message);
        command.Parameters.AddWithValue("timeout", timeout is int value ? value : DBNull.Value);
        return Assert.IsInstanceOfType<string>(await command.ExecuteScalarAsync(token));
    }

    private static async Task<string> ReceiveAsync(NpgsqlConnection backend, int? timeout, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT channel_receive(@timeout)", backend);
        command.Parameters.AddWithValue("timeout", timeout is int value ? value : DBNull.Value);
        return Assert.IsInstanceOfType<string>(await command.ExecuteScalarAsync(token));
    }

    // Waits 300 ms once and pauses the backend in the wait while the observer sets its latch and the timeout passes. A
    // wait that ends before it is seen is not paused.
    private static async Task<string> TimedWaitAsync(NpgsqlConnection backend, NpgsqlConnection observer, string wait,
        string waitEvent, byte[] message, CancellationToken token)
    {
        int process = backend.ProcessID;
        await using var command = new NpgsqlCommand("SELECT latch_timed_wait(@wait, 300, @message)", backend);
        command.Parameters.AddWithValue("wait", wait);
        command.Parameters.AddWithValue("message", message);
        Task<object?> timed = command.ExecuteScalarAsync(token);
        string waiting = $"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid = {process} AND wait_event = '{waitEvent}')";
        long started = Stopwatch.GetTimestamp();
        while (!timed.IsCompleted && !await ScalarAsync<bool>(observer, waiting, token))
        {
            if (Stopwatch.GetElapsedTime(started) > s_deadline)
            {
                Assert.Fail($"Timed out waiting for: {waiting}");
            }

            await Task.Delay(20, token);
        }

        if (!timed.IsCompleted)
        {
            BackendProcess.Pause(process);
            try
            {
                Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT latch_set({process})", token));
                await Task.Delay(1000, token);
            }
            finally
            {
                BackendProcess.Resume(process);
            }
        }

        return Assert.IsInstanceOfType<string>(await timed.WaitAsync(s_deadline, token));
    }

    // The worker has attached and stopped reading once it waits on its latch.
    private static async Task HoldAsync(NpgsqlConnection backend, NpgsqlConnection observer, int worker, CancellationToken token)
    {
        Assert.AreEqual("Success", await SendAsync(backend, Command('H', []), null, token));
        await WaitForWaitEventAsync(observer, worker, "Extension", token);
    }

    private static Task ReleaseAsync(NpgsqlConnection observer, int worker, CancellationToken token)
        => ExecuteAsync(observer, $"INSERT INTO channel_release VALUES ({worker})", token);

    private static async Task WaitForWaitEventAsync(NpgsqlConnection observer, int process, string waitEvent, CancellationToken token)
        => await WaitForAsync(observer,
            $"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid = {process} AND wait_event = '{waitEvent}')", token);

    private static async Task WaitForExitAsync(NpgsqlConnection observer, int process, CancellationToken token)
        => await WaitForAsync(observer, $"SELECT NOT EXISTS(SELECT FROM pg_stat_activity WHERE pid = {process})", token);

    private static async Task WaitForAsync(NpgsqlConnection observer, string sql, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        while (!await ScalarAsync<bool>(observer, sql, token))
        {
            if (Stopwatch.GetElapsedTime(started) > s_deadline)
            {
                Assert.Fail($"Timed out waiting for: {sql}");
            }

            await Task.Delay(20, token);
        }
    }

    private static async Task WaitForLogAsync(int worker, string text, CancellationToken token)
    {
        string expected = "message channel worker " + worker.ToString(CultureInfo.InvariantCulture) + " " + text;
        long started = Stopwatch.GetTimestamp();
        while (!Cluster.ReadServerLog().Contains(expected, StringComparison.Ordinal))
        {
            if (Stopwatch.GetElapsedTime(started) > s_deadline)
            {
                Assert.Fail($"Timed out waiting for the server log to contain: {expected}");
            }

            await Task.Delay(20, token);
        }
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(token));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
