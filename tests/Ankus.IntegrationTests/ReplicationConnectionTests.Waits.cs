using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Npgsql;

namespace Ankus.IntegrationTests;

public sealed partial class ReplicationConnectionTests
{
    /// <summary>
    /// The size of the first result of the commands that end between their results.
    /// </summary>
    private const int FirstResultBytes = 1 << 20;

    /// <summary>
    /// <c>connect_timeout</c> limits each address a connection tries, so an address that drops connection requests
    /// fails after the timeout with libpq's message, and after an address that accepts and never answers, a later
    /// address in the host list still connects. An invalid timeout is refused as libpq refuses it. The host list
    /// allows each address ten seconds, because the later address must start a backend, and a busy Windows host has
    /// taken over three seconds to start one. macOS abandons a dropped request after about eight seconds, so the
    /// list's first address accepts the connection.
    /// </summary>
    /// <param name="replication">Whether it's a replication connection or an ordinary one.</param>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConnectTimeoutsLimitEachAddress(bool replication)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        using DroppingListener listener = await DroppingListener.StartAsync(token);
        var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        string flag = replication ? "true" : "false";
        string dropped = $"host=127.0.0.1 port={listener.Port} dbname={Quote(builder.Database!)} connect_timeout=2";
        string[] failed = (await ScalarAsync<string>(connection, $"SELECT datatype.replication_connect_elapsed(@connection, {flag})", token,
            dropped)).Split('#');
        Assert.StartsWith($"PgException|08006|{(replication ? "could not connect for replication" : "could not connect to the server")}: ", failed[0]);
        Assert.EndsWith("timeout expired|<null>", failed[0]);
        if (failed[0].Contains("connection to server at", StringComparison.Ordinal))
        {
            // libpq 14 and later name the address of each attempt that failed.
            Assert.Contains($"\"127.0.0.1\", port {listener.Port} failed: timeout expired", failed[0]);
        }

        AssertElapsed(2000, failed[1]);

        // The listener's queue completes the connection, which nothing accepts or answers.
        using var silent = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        silent.Listen(8);
        int silentPort = ((IPEndPoint)silent.LocalEndPoint!).Port;
        string list = ConnectionString(connection).Replace($"host={Quote(builder.Host!)} port={builder.Port}",
            $"host={Quote("127.0.0.1," + builder.Host)} port={silentPort},{builder.Port} connect_timeout=10", StringComparison.Ordinal);
        string[] connected = (await ScalarAsync<string>(connection, $"SELECT datatype.replication_connect_elapsed(@connection, {flag})", token,
            list)).Split('#');
        Assert.AreEqual("connected|ready", connected[0]);
        AssertElapsed(10_000, connected[1]);

        string[] invalid = (await ScalarAsync<string>(connection, $"SELECT datatype.replication_connect_elapsed(@connection, {flag})", token,
            ConnectionString(connection) + " connect_timeout=soon")).Split('#');
        Assert.AreEqual($"PgException|08006|{(replication ? "could not connect for replication" : "could not connect to the server")}: " +
            "invalid integer value \"soon\" for connection option \"connect_timeout\"|<null>", invalid[0]);
    }

    /// <summary>
    /// A command or query that outlasts its timeout throws <see cref="TimeoutException"/> once the time is up and
    /// closes the connection, which then refuses use.
    /// </summary>
    /// <param name="mode"><c>execute</c> or <c>query</c>.</param>
    [TestMethod]
    [DataRow("execute")]
    [DataRow("query")]
    public async Task CommandsHonorTheirTimeouts(string mode)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        string application = "ankus_" + Guid.NewGuid().ToString("N");
        try
        {
            string[] parts = (await ScalarAsync<string>(connection,
                $"SELECT datatype.ordinary_timeout(@connection, '{mode}', 'SELECT pg_sleep(600)::text', 1000)", token,
                ConnectionString(connection) + " application_name=" + application)).Split('#');
            Assert.AreEqual("TimeoutException", parts[0]);
            AssertElapsed(1000, parts[1]);
            Assert.AreEqual("InvalidOperationException", parts[2]);
        }
        finally
        {
            await TerminateAsync(connection, application, token);
        }
    }

    /// <summary>
    /// A send to a server that stopped reading throws <see cref="TimeoutException"/> once its time is up, after the
    /// socket's buffers fill, and closes the connection.
    /// </summary>
    [TestMethod]
    public async Task SendsHonorTheirTimeouts()
        => await WithBlockedTableAsync(async (connection, table, connectionString, _, token) =>
        {
            string[] parts = (await ScalarAsync<string>(connection, $"SELECT datatype.ordinary_send_timeout(@connection, '{table}', 1000)",
                token, connectionString)).Split('#');
            Assert.AreEqual("TimeoutException", parts[0]);
            AssertElapsed(1000, parts[1]);
            Assert.AreEqual("InvalidOperationException", parts[2]);
        });

    /// <summary>
    /// A statement timeout or a cancel ends a command's wait and a send's wait with the usual error, and the session
    /// keeps working.
    /// </summary>
    /// <param name="mode"><c>execute</c>, <c>query</c> or <c>send</c>.</param>
    /// <param name="cancel">Whether another session cancels the statement instead of its timeout ending it.</param>
    [TestMethod]
    [DataRow("execute", false)]
    [DataRow("query", true)]
    [DataRow("send", false)]
    [DataRow("send", true)]
    public async Task CancelsAndStatementTimeoutsEndWaits(string mode, bool cancel)
        => await WithBlockedTableAsync(async (connection, table, connectionString, application, token) =>
        {
            string statement = mode == "send"
                ? $"SELECT datatype.ordinary_send_timeout(@connection, '{table}', -1)"
                : $"SELECT datatype.ordinary_timeout(@connection, '{mode}', 'SELECT pg_sleep(600)::text', -1)";
            if (!cancel)
            {
                await ExecuteAsync(connection, "SET statement_timeout = '1s'", token);
            }

            Task<string> call = ScalarAsync<string>(connection, statement, token, connectionString);
            if (cancel)
            {
                await using NpgsqlConnection observer = await PostgresFixture.Cluster.OpenConnectionAsync(token);
                await WaitForRemoteAsync(observer, application, mode == "send" ? "advisory" : "PgSleep", token);
                await WaitForEventAsync(observer, connection.ProcessID, mode == "send" ? "Extension" : "LibPQWalReceiverReceive", token);
                Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT pg_cancel_backend({connection.ProcessID})", token));
            }

            PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => call);
            Assert.AreEqual(PostgresErrorCodes.QueryCanceled, error.SqlState);
            await ExecuteAsync(connection, "RESET statement_timeout", token);
            Assert.AreEqual("1", await ScalarAsync<string>(connection, "SELECT datatype.ordinary_query(@connection, 'SELECT 1', 1)", token,
                connectionString));
        });

    /// <summary>
    /// A command with two results that a cancel, a statement timeout or its own timeout ends after its first result,
    /// while it waits for the second, fails as a command with one result does, and the session and a new connection
    /// keep working.
    /// </summary>
    /// <param name="mode"><c>execute</c> or <c>query</c>.</param>
    /// <param name="ending"><c>cancel</c>, <c>statement_timeout</c> or <c>timeout</c>.</param>
    [TestMethod]
    [DataRow("execute", "cancel")]
    [DataRow("query", "cancel")]
    [DataRow("execute", "statement_timeout")]
    [DataRow("query", "statement_timeout")]
    [DataRow("execute", "timeout")]
    [DataRow("query", "timeout")]
    public async Task CommandsEndedBetweenResultsLeaveTheSessionWorking(string mode, string ending)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        string application = "ankus_" + Guid.NewGuid().ToString("N");
        try
        {
            await EndBetweenResultsAsync(connection, observer, application, mode, ending, token);
        }
        finally
        {
            await TerminateAsync(observer, application, token);
        }
    }

    /// <summary>
    /// Commands that a cancel or a statement timeout ends between their results leave the backend's allocated memory
    /// flat, so closing the connection frees the first result libpq allocated. glibc reports the allocated bytes,
    /// which include libpq's.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task CommandsEndedBetweenResultsFreeTheirResults()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        string application = "ankus_" + Guid.NewGuid().ToString("N");
        (string Mode, string Ending)[] endings = [("execute", "cancel"), ("query", "cancel"), ("execute", "statement_timeout"), ("query", "statement_timeout")];
        try
        {
            long[] witness = await ScalarAsync<long[]>(connection, $"SELECT datatype.guc_lifetime_malloc_witness({FirstResultBytes})", token);
            Assert.IsGreaterThanOrEqualTo(FirstResultBytes, witness[1] - witness[0], "The measure must see an allocation the size of a result.");
            foreach ((string mode, string ending) in endings)
            {
                await EndBetweenResultsAsync(connection, observer, application, mode, ending, token);
            }

            long before = await ScalarAsync<long>(connection, "SELECT datatype.guc_lifetime_malloc_bytes()", token);
            for (int round = 0; round < 4; round++)
            {
                foreach ((string mode, string ending) in endings)
                {
                    await EndBetweenResultsAsync(connection, observer, application, mode, ending, token);
                }
            }

            long after = await ScalarAsync<long>(connection, "SELECT datatype.guc_lifetime_malloc_bytes()", token);
            context.WriteLine($"glibc allocated bytes {before} -> {after} over {4 * endings.Length} commands.");
            Assert.IsLessThan(4L * FirstResultBytes, after - before, "Each leaked first result would keep at least its size.");
        }
        finally
        {
            await TerminateAsync(observer, application, token);
        }
    }

    /// <summary>
    /// A background worker terminated while it connects to an address that drops connection requests, runs a command
    /// or query, sends rows to a server that stopped reading, or ends a copy stops at once and exits cleanly, so
    /// PostgreSQL does not restart it. A worker whose command is canceled keeps running, connects again and queries.
    /// </summary>
    [TestMethod]
    public async Task WorkersStopDuringEachWait()
        => await RunLogicalAsync(async (connection, token) =>
        {
            using DroppingListener listener = await DroppingListener.StartAsync(token);
            string connectionString = ConnectionString(connection);
            var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
            await ExecuteAsync(connection, """
                CREATE TABLE replication_worker_job(id integer PRIMARY KEY, mode text, connection text, starts integer DEFAULT 0, outcome text);
                CREATE TABLE replication_worker_blocked(value text);
                CREATE FUNCTION replication_worker_block() RETURNS trigger LANGUAGE plpgsql AS $$BEGIN PERFORM pg_advisory_xact_lock(306); RETURN NEW; END$$;
                CREATE TRIGGER block BEFORE INSERT ON replication_worker_blocked FOR EACH ROW EXECUTE FUNCTION replication_worker_block();
                """, token);
            await using NpgsqlConnection locker = await OpenLikeAsync(connection, token);
            await ExecuteAsync(locker, "SELECT pg_advisory_lock(306)", token);
            // Each wait is identified by the worker's wait event and, once the remote server has the command, by what the
            // remote backend waits on.
            (string Mode, string Connection, string Event, string? Remote)[] waits =
            [
                ("connect", $"host=127.0.0.1 port={listener.Port} dbname={Quote(builder.Database!)} connect_timeout=600", "LibPQWalReceiverConnect", null),
                ("execute", connectionString, "LibPQWalReceiverReceive", "PgSleep"),
                ("query", connectionString, "LibPQWalReceiverReceive", "PgSleep"),
                ("send", connectionString, "Extension", "advisory"),
                ("endcopy", connectionString, "LibPQWalReceiverReceive", "advisory"),
                ("cancel", connectionString, "LibPQWalReceiverReceive", "PgSleep"),
            ];
            for (int job = 0; job < waits.Length; job++)
            {
                (string mode, string target, string waitEvent, string? remote) = waits[job];
                await using (var insert = new NpgsqlCommand("INSERT INTO replication_worker_job (id, mode, connection) VALUES ($1, $2, $3)", connection))
                {
                    insert.Parameters.AddWithValue(job);
                    insert.Parameters.AddWithValue(mode);
                    insert.Parameters.AddWithValue(target);
                    await insert.ExecuteNonQueryAsync(token);
                }

                int pid = await ScalarAsync<int>(connection, $"SELECT datatype.replication_worker_start({job})", token);
                // The worker appears in pg_stat_activity once it has connected to the database, before it reads its job.
                DateTime started = DateTime.UtcNow;
                while (await ScalarAsync<int>(connection, $"SELECT starts FROM replication_worker_job WHERE id = {job}", token) == 0)
                {
                    Assert.IsLessThan(TimeSpan.FromSeconds(60), DateTime.UtcNow - started, $"{mode}: the worker did not read its job.");
                    await Task.Delay(50, token);
                }

                if (remote is not null)
                {
                    await WaitForRemoteAsync(connection, "ankus_worker_" + mode, remote, token);
                }

                await WaitForEventAsync(connection, pid, waitEvent, token);
                string signal = mode == "cancel" ? "pg_cancel_backend" : "pg_terminate_backend";
                Assert.IsTrue(await ScalarAsync<bool>(connection, $"SELECT {signal}({pid})", token), $"{mode}: the signal was not sent.");
                DateTime signaled = DateTime.UtcNow;
                await WaitForEventAsync(connection, pid, "<gone>", token);
                Assert.IsLessThan(TimeSpan.FromSeconds(10), DateTime.UtcNow - signaled, $"{mode}: the worker took too long to stop.");
                // A worker that failed would start again after its one-second restart delay and count a second start.
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                Assert.AreEqual(mode == "cancel" ? "1|recovered" : "1|<null>", await ScalarAsync<string>(connection,
                    $"SELECT starts || '|' || coalesce(outcome, '<null>') FROM replication_worker_job WHERE id = {job}", token), mode);
            }

            await ExecuteAsync(connection, "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name LIKE 'ankus_worker_%'", token);
        });

    /// <summary>
    /// Runs a command with two results over an ordinary connection and ends it while it waits for the second: by a
    /// cancel from <paramref name="observer"/>, by a statement timeout, or by the command's own timeout. Checks the
    /// error, that the server sent the first result, and that the session and a new connection keep working.
    /// </summary>
    private static async Task EndBetweenResultsAsync(NpgsqlConnection connection, NpgsqlConnection observer, string application,
        string mode, string ending, CancellationToken token)
    {
        string connectionString = ConnectionString(connection) + " application_name=" + application;
        // A server holds small results until its send buffer fills, so the second command's first row, larger than
        // that buffer, sends the first command's result before the sleep.
        string command = $"SELECT repeat(''x'', {FirstResultBytes}); SELECT repeat(''y'', 65536) UNION ALL SELECT pg_sleep(600)::text";
        string statement = $"SELECT datatype.ordinary_timeout(@connection, '{mode}', '{command}', {(ending == "timeout" ? 1000 : -1)})";
        if (ending == "timeout")
        {
            string[] parts = (await ScalarAsync<string>(connection, statement, token, connectionString)).Split('#');
            Assert.AreEqual("TimeoutException", parts[0]);
            AssertElapsed(1000, parts[1]);
            Assert.AreEqual("InvalidOperationException", parts[2]);
        }
        else
        {
            if (ending == "statement_timeout")
            {
                await ExecuteAsync(connection, "SET statement_timeout = '1s'", token);
            }

            Task<string> call = ScalarAsync<string>(connection, statement, token, connectionString);
            if (ending == "cancel")
            {
                await WaitForRemoteAsync(observer, application, "PgSleep", token);
                await WaitForEventAsync(observer, connection.ProcessID, "LibPQWalReceiverReceive", token);
                Assert.IsTrue(await ScalarAsync<bool>(observer, $"SELECT pg_cancel_backend({connection.ProcessID})", token));
            }

            PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => call);
            Assert.AreEqual(PostgresErrorCodes.QueryCanceled, error.SqlState);
            await ExecuteAsync(connection, "RESET statement_timeout", token);
        }

        // The remote backend sleeps on after its client closed, which shows it had sent the first result.
        await WaitForRemoteAsync(observer, application, "PgSleep", token);
        await TerminateAsync(observer, application, token);
        Assert.AreEqual("1", await ScalarAsync<string>(connection, "SELECT datatype.ordinary_query(@connection, 'SELECT 1', 1)", token,
            connectionString));
    }

    /// <summary>
    /// Checks that a call took at least its timeout and ended well before the wait it cut short.
    /// </summary>
    private static void AssertElapsed(int timeout, string milliseconds)
    {
        int elapsed = int.Parse(milliseconds, CultureInfo.InvariantCulture);
        Assert.IsGreaterThanOrEqualTo(timeout - 50, elapsed, "The call ended before its timeout.");
        Assert.IsLessThan(timeout + 20_000, elapsed, "The call outlasted its timeout.");
    }

    /// <summary>
    /// Waits until a backend shows a wait event, or <c>&lt;gone&gt;</c> once it has exited. PostgreSQL 17 derives the
    /// names from their C constants, so <c>LibPQWalReceiverReceive</c> became <c>LibpqwalreceiverReceive</c>; the names
    /// are compared without case.
    /// </summary>
    private static async Task WaitForEventAsync(NpgsqlConnection connection, int pid, string waitEvent, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        string current;
        while (!string.Equals(current = await ScalarAsync<string>(connection,
            $"SELECT coalesce((SELECT coalesce(wait_event, '<none>') FROM pg_stat_activity WHERE pid = {pid}), '<gone>')", token),
            waitEvent, StringComparison.OrdinalIgnoreCase))
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, $"Backend {pid} waits on {current}; {waitEvent} was expected.");
            Assert.AreNotEqual("<gone>", current, $"Backend {pid} exited before it waited on {waitEvent}.");
            await Task.Delay(50, token);
        }
    }

    /// <summary>
    /// Waits until a backend with the application name shows a wait event.
    /// </summary>
    private static async Task WaitForRemoteAsync(NpgsqlConnection connection, string application, string waitEvent, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (!await ScalarAsync<bool>(connection,
            $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE application_name = '{application}' AND lower(wait_event) = lower('{waitEvent}'))", token))
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, $"No {application} backend waits on {waitEvent}.");
            await Task.Delay(50, token);
        }
    }

    /// <summary>
    /// Creates a one-column table whose insert trigger waits for an advisory lock another session holds, runs the test
    /// with a connection string that gives its remote connections an application name, and cleans up after them.
    /// </summary>
    private async Task WithBlockedTableAsync(Func<NpgsqlConnection, string, string, string, CancellationToken, Task> test)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        string suffix = Guid.NewGuid().ToString("N");
        string table = "tests.blocked_" + suffix;
        string application = "ankus_" + suffix;
        int key = RandomNumberGenerator.GetInt32(int.MaxValue);
        await ExecuteAsync(connection, $"""
            CREATE TABLE {table}(value text);
            CREATE FUNCTION tests.block_{suffix}() RETURNS trigger LANGUAGE plpgsql AS $$BEGIN PERFORM pg_advisory_xact_lock({key}); RETURN NEW; END$$;
            CREATE TRIGGER block BEFORE INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION tests.block_{suffix}();
            """, token);
        try
        {
            await using NpgsqlConnection locker = await PostgresFixture.Cluster.OpenConnectionAsync(token);
            await ExecuteAsync(locker, $"SELECT pg_advisory_lock({key})", token);
            await test(connection, table, ConnectionString(connection) + " application_name=" + application, application, token);
        }
        finally
        {
            await TerminateAsync(connection, application, token);
            await ExecuteAsync(connection, $"DROP TABLE {table}; DROP FUNCTION tests.block_{suffix}()", token);
        }
    }

    /// <summary>
    /// Ends the remote backends a test's connections left behind and waits until they exit.
    /// </summary>
    private static async Task TerminateAsync(NpgsqlConnection connection, string application, CancellationToken token)
    {
        await ExecuteAsync(connection, "RESET statement_timeout", token);
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (await ScalarAsync<long>(connection,
            $"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE application_name = '{application}'", token) != 0)
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, "A remote backend did not exit.");
            await Task.Delay(100, token);
        }
    }

    /// <summary>
    /// Opens another session with the same connection string.
    /// </summary>
    private static async Task<NpgsqlConnection> OpenLikeAsync(NpgsqlConnection connection, CancellationToken token)
    {
        var other = new NpgsqlConnection(connection.ConnectionString);
        await other.OpenAsync(token);
        return other;
    }

    /// <summary>
    /// Listens on a loopback port that never completes a connection. Linux and macOS drop a connection request while
    /// a listener's queue is full, so the listener fills its queue first; Windows refuses one instead, so its listener
    /// accepts conditionally, which leaves each request waiting.
    /// </summary>
    private sealed class DroppingListener : IDisposable
    {
        /// <summary>
        /// The <c>SO_CONDITIONAL_ACCEPT</c> socket option.
        /// </summary>
        private const SocketOptionName ConditionalAccept = (SocketOptionName)0x3002;

        private readonly Socket _listener;

        private readonly List<Socket> _clients = [];

        private DroppingListener(Socket listener) => _listener = listener;

        /// <summary>
        /// Gets the port.
        /// </summary>
        public int Port => ((IPEndPoint)_listener.LocalEndPoint!).Port;

        /// <summary>
        /// Starts a listener and checks that a connection to it stays incomplete.
        /// </summary>
        public static async Task<DroppingListener> StartAsync(CancellationToken token)
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var dropping = new DroppingListener(listener);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    listener.SetSocketOption(SocketOptionLevel.Socket, ConditionalAccept, true);
                }

                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                // A Windows listener's queue holds the waiting requests, so it is long enough that none is refused.
                listener.Listen(OperatingSystem.IsWindows() ? 64 : 1);
                for (int attempt = 0; attempt < 64; attempt++)
                {
                    if (!await dropping.ConnectsAsync(token))
                    {
                        return dropping;
                    }
                }

                throw new InvalidOperationException("Every connection to the full listener completed.");
            }
            catch
            {
                dropping.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Connects a client and reports whether the connection completed within half a second.
        /// </summary>
        private async Task<bool> ConnectsAsync(CancellationToken token)
        {
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _clients.Add(client);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                await client.ConnectAsync(_listener.LocalEndPoint!, timeout.Token);
                return true;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return false;
            }
        }

        /// <summary>
        /// Closes the listener and its clients.
        /// </summary>
        public void Dispose()
        {
            foreach (Socket client in _clients)
            {
                client.Dispose();
            }

            _listener.Dispose();
        }
    }
}
