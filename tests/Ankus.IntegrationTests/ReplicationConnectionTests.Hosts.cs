using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Npgsql;

namespace Ankus.IntegrationTests;

public sealed partial class ReplicationConnectionTests
{
    /// <summary>
    /// A server that rejects the login ends the connect with its error, as libpq's <c>PQconnectPoll</c> does, so a
    /// later host in the list is not tried.
    /// </summary>
    [TestMethod]
    public async Task ConnectionsStopAtARejectedLogin()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await using FakeServer rejecting = FakeServer.Start(Reject, IPAddress.Loopback);
        var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        string[] parts = (await ScalarAsync<string>(connection, "SELECT datatype.replication_connect_elapsed(@connection, false)", token,
            HostsConnectionString(connection, $"127.0.0.1,{builder.Host}", $"{rejecting.Port},{builder.Port}"))).Split('#');
        Assert.StartsWith("PgException|08006|could not connect to the server: ", parts[0]);
        Assert.Contains("password authentication failed for user", parts[0]);
        Assert.AreEqual(1, rejecting.Connections);
        Assert.AreEqual("1", await ScalarAsync<string>(connection, "SELECT datatype.ordinary_query(@connection, 'SELECT 1', 1)", token,
            ConnectionString(connection)));
    }

    /// <summary>
    /// Each host name is looked up when its turn comes, as libpq does, so a host's lookup follows the attempts on the
    /// hosts before it. Here a read-only server fails <c>target_session_attrs=read-write</c>, the next host's name
    /// doesn't resolve, and the third host rejects the login.
    /// </summary>
    [TestMethod]
    public async Task HostNamesResolveWhenTheirTurnComes()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        ConcurrentQueue<string> queries = [];
        await using FakeServer readOnly = FakeServer.Start(async (session, cancellation) =>
        {
            await session.SendAsync(cancellation, FakeSession.Login());
            while (await session.ReadQueryAsync(cancellation) is string query)
            {
                queries.Enqueue(query);
                await session.SendAsync(cancellation, FakeSession.Rows("transaction_read_only", "on"), FakeSession.Complete("SHOW"),
                    FakeSession.Ready());
            }
        }, IPAddress.Loopback);
        await using FakeServer rejecting = FakeServer.Start(Reject, IPAddress.Loopback);
        string message = (await ScalarAsync<string>(connection, "SELECT datatype.replication_connect_elapsed(@connection, false)", token,
            HostsConnectionString(connection, "127.0.0.1,unresolvable.invalid,127.0.0.1", $"{readOnly.Port},{readOnly.Port},{rejecting.Port}",
                "target_session_attrs=read-write"))).Split('#')[0];
        Assert.StartsWith("PgException|08006|could not connect to the server: ", message);
        int readOnlyAt = message.IndexOf(readOnly.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        int lookupAt = message.IndexOf("could not translate host name \"unresolvable.invalid\"", StringComparison.Ordinal);
        int rejectedAt = message.IndexOf("password authentication failed for user", StringComparison.Ordinal);
        Assert.IsGreaterThan(0, readOnlyAt, message);
        Assert.IsGreaterThan(readOnlyAt, lookupAt, message);
        Assert.IsGreaterThan(lookupAt, rejectedAt, message);
        Assert.AreSequenceEqual<string>(["SHOW transaction_read_only"], [.. queries]);
        Assert.AreEqual(1, rejecting.Connections);
    }

    /// <summary>
    /// A server that is starting up, SQLSTATE 57P03, sends libpq 14 and later on to the next host without the
    /// starting host's other addresses, here those of <c>localhost</c>; libpq 13 ends the connect there.
    /// </summary>
    [TestMethod]
    public async Task StartingServersPassToTheNextHost()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        IPAddress[] addresses = [.. (await Dns.GetHostAddressesAsync("localhost", token)).Where(IPAddress.IsLoopback).Distinct()];
        await using FakeServer starting = FakeServer.Start((session, cancellation) =>
            session.SendAsync(cancellation, FakeSession.Error("57P03", "the database system is starting up")), addresses);
        var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        string outcome = (await ScalarAsync<string>(connection, "SELECT datatype.replication_connect_elapsed(@connection, false)", token,
            HostsConnectionString(connection, $"localhost,{builder.Host}", $"{starting.Port},{builder.Port}"))).Split('#')[0];
        if (outcome != "connected|ready")
        {
            // libpq 13 names no address in its messages.
            Assert.StartsWith("PgException|08006|could not connect to the server: ", outcome);
            Assert.Contains("the database system is starting up", outcome);
            Assert.DoesNotContain("connection to server at", outcome);
        }

        Assert.AreEqual(1, starting.Connections, $"localhost has {addresses.Length} loopback addresses.");
    }

    /// <summary>
    /// <see cref="PgReplicationReceiveStatus.TimedOut"/> comes back with the connection open while a copy's data has
    /// ended and the server holds back its CommandComplete or ReadyForQuery, <see cref="TimeSpan.Zero"/> returns at
    /// once, and a later receive picks up the result.
    /// </summary>
    /// <param name="milliseconds">The receive timeout while the result is held back.</param>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1000)]
    public async Task ReceiveTimeoutsKeepACopysResultForTheNextCall(int milliseconds)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        TaskCompletionSource complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> queries = [];
        await using FakeServer holding = FakeServer.Start(async (session, cancellation) =>
        {
            await session.SendAsync(cancellation, FakeSession.Login());
            while (await session.ReadQueryAsync(cancellation) is string query)
            {
                queries.Enqueue(query);
                if (query.StartsWith("COPY", StringComparison.Ordinal))
                {
                    await session.SendAsync(cancellation, FakeSession.CopyOut(), FakeSession.CopyData("one\n"), FakeSession.CopyDone());
                    // A receive that waits without a limit gets the result in the end.
                    await Task.WhenAny(complete.Task, Task.Delay(TimeSpan.FromSeconds(15), cancellation));
                    await session.SendAsync(cancellation, FakeSession.Complete("COPY 1"));
                    completed.TrySetResult();
                    await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromSeconds(15), cancellation));
                    await session.SendAsync(cancellation, FakeSession.Ready());
                }
                else if (query == "SELECT 1")
                {
                    await session.SendAsync(cancellation, FakeSession.Rows("?column?", "1"), FakeSession.Complete("SELECT 1"), FakeSession.Ready());
                }
                else
                {
                    // The connection's setup runs five SET commands.
                    await session.SendAsync(cancellation, [.. Enumerable.Repeat(FakeSession.Complete("SET"), query.Split(';').Length), FakeSession.Ready()]);
                }
            }
        }, IPAddress.Loopback);
        try
        {
            Assert.AreEqual(180000, await ScalarAsync<int>(connection, "SELECT datatype.replication_keep(@connection, false)", token,
                $"host=127.0.0.1 port={holding.Port} dbname=fake user=fake"));
            Assert.IsTrue(await ScalarAsync<bool>(connection, "SELECT datatype.replication_kept_start_copy('COPY held TO STDOUT')", token));
            Assert.StartsWith("Message|one\n|", await ReceiveKeptAsync(connection, 60000, token));
            await AssertHeldBackAsync(connection, milliseconds, token);
            complete.TrySetResult();
            await completed.Task.WaitAsync(token);
            await AssertHeldBackAsync(connection, milliseconds, token);
            ready.TrySetResult();
            Assert.StartsWith("Ended||", await ReceiveKeptAsync(connection, 60000, token));
            Assert.AreEqual("1", await ScalarAsync<string>(connection, "SELECT datatype.replication_kept_query('SELECT 1', 1)", token));
            Assert.AreEqual("SELECT 1", queries.Last());
        }
        finally
        {
            complete.TrySetResult();
            ready.TrySetResult();
            _ = await ScalarAsync<bool>(connection, "SELECT datatype.replication_kept_close()", token);
        }
    }

    /// <summary>
    /// A server's error that ends a stream, with ReadyForQuery held back, waits in the connection while
    /// <see cref="PgReplicationConnection.Receive"/> times out or wakes. The next <c>EndStreaming</c> or <c>Send</c>
    /// waits for the rest of the result and throws the error as <see cref="PgRemoteException"/>, and the connection runs
    /// commands again. A second error that arrives during that wait leaves the first one reported.
    /// </summary>
    /// <param name="stop">How the receive before the call ends: <c>timeout</c> or <c>woken</c>.</param>
    /// <param name="call">The call that reports the error: <c>end</c> for EndStreaming, or <c>send</c>.</param>
    /// <param name="errors">How many errors the server sends.</param>
    [TestMethod]
    [DataRow("timeout", "end", 1)]
    [DataRow("woken", "end", 1)]
    [DataRow("timeout", "send", 1)]
    [DataRow("woken", "send", 1)]
    [DataRow("timeout", "end", 2)]
    public async Task StreamErrorsReachTheNextCall(string stop, string call, int errors)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await using NpgsqlConnection observer = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using FakeServer failing = FakeServer.Start(async (session, cancellation) =>
        {
            await session.SendAsync(cancellation, FakeSession.Login());
            while (await session.ReadQueryAsync(cancellation) is string query)
            {
                if (query.StartsWith("START_REPLICATION", StringComparison.Ordinal))
                {
                    await session.SendAsync(cancellation, FakeSession.CopyBoth(), FakeSession.CopyData("one"),
                        FakeSession.Error("XX000", "the fake stream failed", "ERROR"));
                    // A call that waits without a limit gets ReadyForQuery in the end.
                    await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromSeconds(20), cancellation));
                    if (errors > 1)
                    {
                        await session.SendAsync(cancellation, FakeSession.Error("XX000", "the fake stream failed again", "ERROR"));
                    }

                    await session.SendAsync(cancellation, FakeSession.Ready());
                }
                else if (query == "SELECT 1")
                {
                    await session.SendAsync(cancellation, FakeSession.Rows("?column?", "1"), FakeSession.Complete("SELECT 1"), FakeSession.Ready());
                }
                else
                {
                    await session.SendAsync(cancellation, [.. Enumerable.Repeat(FakeSession.Complete("SET"), query.Split(';').Length), FakeSession.Ready()]);
                }
            }
        }, IPAddress.Loopback);
        try
        {
            Assert.AreEqual(180000, await ScalarAsync<int>(connection, "SELECT datatype.replication_keep(@connection, false)", token,
                $"host=127.0.0.1 port={failing.Port} dbname=fake user=fake"));
            Assert.IsTrue(await ScalarAsync<bool>(connection,
                "SELECT datatype.replication_kept_start_copy('START_REPLICATION SLOT \"fake\" LOGICAL 0/0')", token));
            Assert.StartsWith("Message|one|", await ReceiveKeptAsync(connection, 60000, token));
            if (stop == "timeout")
            {
                await AssertHeldBackAsync(connection, 1000, token);
            }
            else
            {
                // NOTIFY sets the latch of each backend that listens on the channel.
                string channel = "ankus_wake_" + Guid.NewGuid().ToString("N");
                await ExecuteAsync(connection, $"LISTEN {channel}", token);
                Task<string> receiving = ReceiveKeptAsync(connection, -1, token);
                await WaitWhileRunningAsync(observer, connection.ProcessID, "Extension", receiving, token);
                await ExecuteAsync(observer, $"NOTIFY {channel}", token);
                Assert.StartsWith("Woken||", await receiving);
            }

            Task<string> finishing = ScalarAsync<string>(connection, call == "end"
                ? "SELECT datatype.replication_kept_finish(NULL, 60000)"
                : "SELECT datatype.replication_kept_finish('feedback', 60000)", token);
            await WaitWhileRunningAsync(observer, connection.ProcessID, "LibPQWalReceiverReceive", finishing, token);
            ready.TrySetResult();
            string outcome = (await finishing).Split('#')[0];
            Assert.StartsWith("remote|XX000|the fake stream failed|", outcome);
            Assert.AreEqual("1", await ScalarAsync<string>(connection, "SELECT datatype.replication_kept_query('SELECT 1', 1)", token));
        }
        finally
        {
            ready.TrySetResult();
            _ = await ScalarAsync<bool>(connection, "SELECT datatype.replication_kept_close()", token);
        }
    }

    /// <summary>
    /// Waits until a backend shows a wait event or a call on its session has returned.
    /// </summary>
    private static async Task WaitWhileRunningAsync(NpgsqlConnection observer, int pid, string waitEvent, Task call, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (!call.IsCompleted && !string.Equals(await ScalarAsync<string>(observer,
            $"SELECT coalesce((SELECT wait_event FROM pg_stat_activity WHERE pid = {pid}), '<none>')", token), waitEvent,
            StringComparison.OrdinalIgnoreCase))
        {
            Assert.IsLessThan(deadline, DateTime.UtcNow, $"Backend {pid} never waited on {waitEvent}.");
            await Task.Delay(50, token);
        }
    }

    /// <summary>
    /// Receives while the server holds back the rest of a copy's result and checks that the call timed out in time.
    /// Other tests share the cluster, and a <c>DROP DATABASE</c> there sets every backend's latch through a process
    /// signal barrier on PostgreSQL 15 and later, so a receive that woke early is repeated.
    /// </summary>
    private static async Task AssertHeldBackAsync(NpgsqlConnection connection, int milliseconds, CancellationToken token)
    {
        string[] parts = (await ReceiveKeptAsync(connection, milliseconds, token)).Split('|');
        for (int attempt = 0; attempt < 10 && parts[0] == "Woken"; attempt++)
        {
            parts = (await ReceiveKeptAsync(connection, milliseconds, token)).Split('|');
        }

        Assert.AreEqual("TimedOut", parts[0], string.Join('|', parts));
        if (milliseconds == 0)
        {
            Assert.IsLessThan(1000, int.Parse(parts[2], CultureInfo.InvariantCulture), "A receive without a timeout waited.");
        }
        else
        {
            AssertElapsed(milliseconds, parts[2]);
        }
    }

    /// <summary>
    /// Rejects a login as a server does for a wrong password.
    /// </summary>
    private static Task Reject(FakeSession session, CancellationToken token)
        => session.SendAsync(token, FakeSession.Error("28P01", "password authentication failed for user \"fake\""));

    /// <summary>
    /// Receives on the connection the backend keeps and returns the status, message and milliseconds.
    /// </summary>
    private static Task<string> ReceiveKeptAsync(NpgsqlConnection connection, int milliseconds, CancellationToken token)
        => ScalarAsync<string>(connection, $"SELECT datatype.replication_kept_receive({milliseconds})", token);

    /// <summary>
    /// Writes a connection string for a host list, with this cluster's database, user and password.
    /// </summary>
    private static string HostsConnectionString(NpgsqlConnection connection, string hosts, string ports, string options = "")
    {
        var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        string text = $"host={Quote(hosts)} port={Quote(ports)} dbname={Quote(builder.Database!)} user={Quote(builder.Username!)} {options}";
        return builder.Password is { Length: > 0 } password ? text + " password=" + Quote(password) : text;
    }
}
