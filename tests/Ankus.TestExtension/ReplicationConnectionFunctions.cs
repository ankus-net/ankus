using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Ankus.TestExtension;

/// <summary>
/// Opens replication connections from a backend to the cluster it runs in, as a logical replication worker would.
/// </summary>
public static class ReplicationConnectionFunctions
{
    /// <summary>
    /// The connection <see cref="ReplicationKeep"/> opened, which this backend keeps between calls.
    /// </summary>
    private static PgReplicationConnection? s_kept;

    /// <summary>
    /// Runs a query over a replication connection and returns its rows.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="query">The query.</param>
    /// <param name="columns">The query's column count.</param>
    /// <returns>Rows separated by semicolons and values by bars, with NULL shown as <c>&lt;null&gt;</c>, after the
    /// server version.</returns>
    [PgFunction]
    public static string ReplicationQuery(string connection, string query, int columns)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        return replication.ServerVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + Format(replication.Query(query, columns));
    }

    /// <summary>
    /// Runs a query over an ordinary connection and returns its rows.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="query">The query.</param>
    /// <param name="columns">The query's column count.</param>
    /// <returns>Rows separated by semicolons and values by bars, with NULL shown as <c>&lt;null&gt;</c>.</returns>
    [PgFunction]
    public static string OrdinaryQuery(string connection, string query, int columns)
    {
        using PgReplicationConnection ordinary = PgReplicationConnection.Connect(connection, "ankus_ordinary", replication: false);
        return Format(ordinary.Query(query, columns));
    }

    /// <summary>
    /// Copies a table's rows out over an ordinary connection.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="table">The table to copy.</param>
    /// <returns>The copied lines separated by semicolons.</returns>
    [PgFunction]
    public static string OrdinaryCopy(string connection, string table)
    {
        using PgReplicationConnection ordinary = PgReplicationConnection.Connect(connection, "ankus_ordinary", replication: false);
        ordinary.StartCopy("COPY " + table + " TO STDOUT");
        var lines = new List<string>();
        while (true)
        {
            PgReplicationReceiveStatus status = ordinary.Receive(TimeSpan.FromSeconds(30), out ReadOnlySpan<byte> message);
            if (status == PgReplicationReceiveStatus.Ended)
            {
                break;
            }

            if (status != PgReplicationReceiveStatus.Message)
            {
                throw new InvalidOperationException("The copy stopped without ending: " + status);
            }

            lines.Add(Encoding.UTF8.GetString(message).TrimEnd('\n'));
        }

        return string.Join(';', lines);
    }

    /// <summary>
    /// Runs a failing query, then shows the connection still works.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <returns>The remote SQLSTATE, message and a later query's result.</returns>
    [PgFunction]
    public static string ReplicationRemoteError(string connection)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        try
        {
            _ = replication.Query("SELECT 1 / 0", 1);
            return "no error";
        }
        catch (PgRemoteException exception)
        {
            return (exception.SqlState ?? "none") + "|" + exception.Message + "|" + Format(replication.Query("SELECT 42", 1));
        }
    }

    /// <summary>
    /// Copies a table's rows out over a replication connection, then runs a query on the same connection.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="table">The table to copy.</param>
    /// <returns>The copied lines separated by semicolons, then the query's result.</returns>
    [PgFunction]
    public static string ReplicationCopy(string connection, string table)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        replication.StartCopy("COPY " + table + " TO STDOUT");
        var lines = new List<string>();
        while (true)
        {
            PgReplicationReceiveStatus status = replication.Receive(TimeSpan.FromSeconds(30), out ReadOnlySpan<byte> message);
            if (status == PgReplicationReceiveStatus.Ended)
            {
                break;
            }

            if (status != PgReplicationReceiveStatus.Message)
            {
                throw new InvalidOperationException("The copy stopped without ending: " + status);
            }

            lines.Add(Encoding.UTF8.GetString(message).TrimEnd('\n'));
        }

        return string.Join(';', lines) + "|" + Format(replication.Query("SELECT 'after'", 1));
    }

    /// <summary>
    /// Streams a logical slot's changes until enough rows arrive, confirming them with a status update.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="slot">A slot that uses the <c>test_decoding</c> plugin.</param>
    /// <param name="changes">The number of change lines to collect.</param>
    /// <returns>The change lines, separated by semicolons.</returns>
    [PgFunction]
    public static string ReplicationStream(string connection, string slot, int changes)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        replication.StartCopy("START_REPLICATION SLOT \"" + slot + "\" LOGICAL 0/0 (\"include-xids\" '0', \"skip-empty-xacts\" '1')");
        var lines = new List<string>();
        long position = 0;
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (lines.Count < changes)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The stream sent " + lines.Count + " of " + changes + " changes.");
            }

            if (replication.Receive(TimeSpan.FromSeconds(1), out ReadOnlySpan<byte> message) != PgReplicationReceiveStatus.Message)
            {
                continue;
            }

            if (message[0] == (byte)'w')
            {
                // XLogData: the start and end of the change's WAL, the send time, then the plugin's output.
                position = BinaryPrimitives.ReadInt64BigEndian(message[9..]);
                string text = Encoding.UTF8.GetString(message[25..]);
                if (text.StartsWith("table ", StringComparison.Ordinal))
                {
                    lines.Add(text);
                }
            }
            else if (message[0] == (byte)'k' && message[17] == 1)
            {
                SendStatus(replication, position);
            }
        }

        SendStatus(replication, position);
        replication.EndStreaming();
        return string.Join(';', lines);
    }

    /// <summary>
    /// Waits on an idle stream for a message that never comes, so the statement's own timeout ends the call.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="slot">A slot with nothing to send.</param>
    /// <returns>Never returns normally.</returns>
    [PgFunction]
    public static string ReplicationWaitForever(string connection, string slot)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        replication.StartCopy("START_REPLICATION SLOT \"" + slot + "\" LOGICAL 0/0");
        while (true)
        {
            if (replication.Receive(Timeout.InfiniteTimeSpan, out ReadOnlySpan<byte> message) == PgReplicationReceiveStatus.Ended)
            {
                return "ended";
            }

            if (message.Length > 0 && message[0] == (byte)'w')
            {
                return "change";
            }
        }
    }

    /// <summary>
    /// Shows that a closed connection refuses further use.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <returns>The exception's type name.</returns>
    [PgFunction]
    public static string ReplicationUseAfterDispose(string connection)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        replication.Dispose();
        replication.Dispose();
        try
        {
            _ = replication.Query("SELECT 1", 1);
            return "no error";
        }
        catch (ObjectDisposedException exception)
        {
            return exception.GetType().Name;
        }
    }

    /// <summary>
    /// Opens a connection this backend keeps after the statement and transaction that opened it end.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="replication">Whether it's a replication connection or an ordinary one.</param>
    /// <returns>The server version.</returns>
    [PgFunction]
    public static int ReplicationKeep(string connection, bool replication)
    {
        s_kept?.Dispose();
        s_kept = PgReplicationConnection.Connect(connection, "ankus_kept", replication);
        return s_kept.ServerVersion;
    }

    /// <summary>
    /// Runs a query on the connection <see cref="ReplicationKeep"/> opened, in a later statement or transaction.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="columns">The query's column count.</param>
    /// <returns>Rows separated by semicolons and values by bars.</returns>
    [PgFunction]
    public static string ReplicationKeptQuery(string query, int columns)
        => Format((s_kept ?? throw new InvalidOperationException("No connection is kept.")).Query(query, columns));

    /// <summary>
    /// Starts a copy on the connection <see cref="ReplicationKeep"/> opened.
    /// </summary>
    /// <param name="command">The copy command.</param>
    /// <returns>True once the copy started.</returns>
    [PgFunction]
    public static bool ReplicationKeptStartCopy(string command)
    {
        (s_kept ?? throw new InvalidOperationException("No connection is kept.")).StartCopy(command, TimeSpan.FromSeconds(60));
        return true;
    }

    /// <summary>
    /// Receives a copy message on the connection <see cref="ReplicationKeep"/> opened.
    /// </summary>
    /// <param name="milliseconds">How long to wait, or -1 for no limit.</param>
    /// <returns>The status, the message as text and the milliseconds the call took, separated by bars.</returns>
    [PgFunction]
    public static string ReplicationKeptReceive(int milliseconds)
    {
        PgReplicationConnection kept = s_kept ?? throw new InvalidOperationException("No connection is kept.");
        TimeSpan timeout = milliseconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(milliseconds);
        long started = Stopwatch.GetTimestamp();
        PgReplicationReceiveStatus status = kept.Receive(timeout, out ReadOnlySpan<byte> message);
        long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return status + "|" + Encoding.UTF8.GetString(message) + "|" + elapsed.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Ends streaming, or sends a message when <paramref name="message"/> is given, on the connection
    /// <see cref="ReplicationKeep"/> opened.
    /// </summary>
    /// <param name="message">The message to send, or null to end streaming.</param>
    /// <param name="milliseconds">How long to wait, or -1 for no limit.</param>
    /// <returns><c>no error</c> or the exception's description, then the milliseconds the call took, separated by a
    /// hash.</returns>
    [PgFunction]
    public static string ReplicationKeptFinish(string? message, int milliseconds)
    {
        PgReplicationConnection kept = s_kept ?? throw new InvalidOperationException("No connection is kept.");
        TimeSpan timeout = milliseconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(milliseconds);
        long started = Stopwatch.GetTimestamp();
        string outcome = Describe(() =>
        {
            if (message is null)
            {
                kept.EndStreaming(timeout);
            }
            else
            {
                kept.Send(Encoding.UTF8.GetBytes(message), timeout);
            }
        });
        long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return outcome + "#" + elapsed.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Closes the connection <see cref="ReplicationKeep"/> opened.
    /// </summary>
    /// <returns>Whether one was open.</returns>
    [PgFunction]
    public static bool ReplicationKeptClose()
    {
        bool open = s_kept is not null;
        s_kept?.Dispose();
        s_kept = null;
        return open;
    }

    /// <summary>
    /// Copies a remote table into a local one and runs a query on the same connection afterward.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="command">The <c>COPY ... TO STDOUT</c> command.</param>
    /// <param name="table">The local table's OID.</param>
    /// <param name="columns">The local columns as a comma-separated list, or null for all.</param>
    /// <returns>The row count and the follow-up query's value.</returns>
    [PgFunction]
    public static string ReplicationCopyInto(string connection, string command, uint table, string? columns)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        replication.StartCopy(command);
        long rows = replication.CopyInto(table, columns?.Split(','));
        return rows.ToString(CultureInfo.InvariantCulture) + "|" + replication.Query("SELECT 'ready'", 1)[0][0];
    }

    /// <summary>
    /// Uploads rows with text, binary and NULL bind parameters over an ordinary connection, then reads them back as
    /// text and in binary format.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <returns>The text rows, then the binary rows in hexadecimal, then the errors misuse raises.</returns>
    [PgFunction]
    public static string OrdinaryParameters(string connection)
    {
        using PgReplicationConnection ordinary = PgReplicationConnection.Connect(connection, "ankus_parameters", replication: false);
        TimeSpan timeout = TimeSpan.FromSeconds(60);
        byte[] payload = [0, 1, 2, 0xff, (byte)'\'', (byte)'\\'];
        byte[] number = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, -7);
        ordinary.Execute("CREATE TEMPORARY TABLE uploaded (id integer, payload bytea, note text)", timeout);
        ordinary.Execute("INSERT INTO uploaded VALUES ($1, $2, $3)", timeout,
            PgReplicationParameter.Binary(number, (uint)PgBuiltInOid.Int4Oid),
            PgReplicationParameter.Binary(payload.AsMemory(1, 4), (uint)PgBuiltInOid.ByteaOid),
            PgReplicationParameter.Text("café 😀"));
        ordinary.Execute("INSERT INTO uploaded VALUES ($1, $2, $3)", timeout,
            PgReplicationParameter.Text("8", (uint)PgBuiltInOid.Int4Oid),
            PgReplicationParameter.Binary(null, (uint)PgBuiltInOid.ByteaOid),
            default);
        string text = Format(ordinary.Query("SELECT id, payload, note FROM uploaded WHERE id > $1 ORDER BY id", 3, timeout,
            PgReplicationParameter.Text("-100")));
        string binary = string.Join(';', ordinary.QueryBinary("SELECT payload, $1::bytea, note FROM uploaded ORDER BY id", 3, timeout,
            PgReplicationParameter.Binary(payload, (uint)PgBuiltInOid.ByteaOid))
            .Select(static row => string.Join('|', row.Select(static value => value is null ? "<null>" : Convert.ToHexString(value)))));
        string invalid = Describe(() => ordinary.Query("SELECT $1::integer", 1, timeout, PgReplicationParameter.Text("forty")));
        string rows = Describe(() => ordinary.Execute("SELECT $1", timeout, PgReplicationParameter.Text("x")));
        string width = Describe(() => ordinary.QueryBinary("SELECT 1, 2", 1, timeout));
        string count = ordinary.Query("SELECT count(*) FROM uploaded", 1, timeout)[0][0]!;
        return text + "#" + binary + "#" + invalid + "#" + rows + "#" + width + "#" + count;
    }

    /// <summary>
    /// Sends bind parameters over a replication connection, which refuses the extended query protocol, then runs a
    /// query on the same connection.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <returns>The refusal, then the later query's result.</returns>
    [PgFunction]
    public static string ReplicationParameters(string connection)
    {
        using PgReplicationConnection replication = PgReplicationConnection.Connect(connection, "ankus_test");
        string refused = Describe(() => replication.Query("SELECT $1", 1, TimeSpan.FromSeconds(60), PgReplicationParameter.Text("x")));
        return refused + "#" + Format(replication.Query("SELECT 'after'", 1));
    }

    /// <summary>
    /// Raises an error with a detail, a hint and a context on the server.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="replication">Whether to use a replication connection or an ordinary one.</param>
    /// <returns>The remote SQLSTATE, message, detail, hint and context, then a later query's result.</returns>
    [PgFunction]
    public static string ReplicationRemoteFields(string connection, bool replication)
    {
        using PgReplicationConnection remote = PgReplicationConnection.Connect(connection, "ankus_test", replication);
        string failure = Describe(() => remote.Execute(
            "DO $$BEGIN RAISE EXCEPTION 'remote failure' USING ERRCODE = '22023', DETAIL = 'the detail', HINT = 'the hint'; END$$"));
        return failure + "#" + Format(remote.Query("SELECT 'after'", 1));
    }

    /// <summary>
    /// Copies rows into a table with <c>COPY ... FROM STDIN</c>, one message per row and then several rows in one
    /// message, and reports what a later query sees.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="table">The table to copy into.</param>
    /// <param name="rows">The rows in COPY's text format, without their newlines.</param>
    /// <returns>The command tag or the remote failure, the errors misuse raises, then the table's row count.</returns>
    [PgFunction]
    public static string OrdinaryCopyIn(string connection, string table, string[] rows)
    {
        using PgReplicationConnection ordinary = PgReplicationConnection.Connect(connection, "ankus_copy_in", replication: false);
        TimeSpan timeout = TimeSpan.FromSeconds(60);
        string outside = Describe(() => ordinary.Send("1\n"u8)) + "|" + Describe(() => ordinary.EndCopy());
        ordinary.StartCopy("COPY " + table + " FROM STDIN", timeout);
        string result;
        try
        {
            int half = rows.Length / 2;
            for (int index = 0; index < half; index++)
            {
                ordinary.Send(Encoding.UTF8.GetBytes(rows[index] + "\n"), timeout);
            }

            ordinary.Send(Encoding.UTF8.GetBytes(string.Concat(rows.Skip(half).Select(static row => row + "\n"))), timeout);
            result = ordinary.EndCopy(timeout);
        }
        catch (PgRemoteException exception)
        {
            result = Describe(exception);
        }

        return result + "#" + outside + "#" + ordinary.Query("SELECT count(*) FROM " + table, 1)[0][0];
    }

    /// <summary>
    /// Runs a command that outlasts its timeout, then shows the connection is closed.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="mode"><c>execute</c> or <c>query</c>.</param>
    /// <param name="command">The command.</param>
    /// <param name="milliseconds">The timeout, or -1 for none.</param>
    /// <returns>The error, the milliseconds the call took, then the error a later call raises.</returns>
    [PgFunction]
    public static string OrdinaryTimeout(string connection, string mode, string command, int milliseconds)
    {
        using PgReplicationConnection ordinary = PgReplicationConnection.Connect(connection, "ankus_timeout", replication: false);
        TimeSpan timeout = milliseconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(milliseconds);
        long started = Stopwatch.GetTimestamp();
        string failure = Describe(() =>
        {
            if (mode == "execute")
            {
                ordinary.Execute(command, timeout);
            }
            else
            {
                _ = ordinary.Query(command, 1, timeout);
            }
        });
        long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return failure + "#" + elapsed.ToString(CultureInfo.InvariantCulture) + "#" + Describe(() => ordinary.Query("SELECT 1", 1));
    }

    /// <summary>
    /// Sends rows to a <c>COPY ... FROM STDIN</c> whose server stopped reading until a send cannot finish in time.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="table">A table whose insert trigger blocks.</param>
    /// <param name="milliseconds">Each send's timeout, or -1 for none.</param>
    /// <returns>The error, the milliseconds the last send took, then the error a later call raises.</returns>
    [PgFunction]
    public static string OrdinarySendTimeout(string connection, string table, int milliseconds)
    {
        using PgReplicationConnection ordinary = PgReplicationConnection.Connect(connection, "ankus_send_timeout", replication: false);
        TimeSpan timeout = milliseconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(milliseconds);
        ordinary.StartCopy("COPY " + table + " FROM STDIN", TimeSpan.FromSeconds(60));
        byte[] rows = Rows();
        long started = Stopwatch.GetTimestamp();
        string failure = "the server read every row";
        try
        {
            for (long sent = 0; sent < 1L << 30; sent += rows.Length)
            {
                started = Stopwatch.GetTimestamp();
                ordinary.Send(rows, timeout);
            }
        }
        catch (TimeoutException exception)
        {
            failure = Describe(exception);
        }

        long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return failure + "#" + elapsed.ToString(CultureInfo.InvariantCulture) + "#" + Describe(() => ordinary.Send(rows));
    }

    /// <summary>
    /// Opens a connection and reports how long it took.
    /// </summary>
    /// <param name="connection">The connection string.</param>
    /// <param name="replication">Whether to open a replication connection or an ordinary one.</param>
    /// <returns>The outcome, then the milliseconds the connect took.</returns>
    [PgFunction]
    public static string ReplicationConnectElapsed(string connection, bool replication)
    {
        long started = Stopwatch.GetTimestamp();
        string outcome;
        try
        {
            using PgReplicationConnection opened = PgReplicationConnection.Connect(connection, "ankus_connect", replication);
            outcome = "connected|" + opened.Query("SELECT 'ready'", 1)[0][0];
        }
        catch (PgException exception)
        {
            outcome = Describe(exception);
        }

        long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return outcome + "#" + elapsed.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Runs an action and describes the exception it throws.
    /// </summary>
    internal static string Describe(Action action)
    {
        try
        {
            action();
            return "no error";
        }
        catch (Exception exception) when (exception is PgException or PgRemoteException or InvalidOperationException or TimeoutException)
        {
            return Describe(exception);
        }
    }

    /// <summary>
    /// Describes an exception as its type and, for PostgreSQL errors, its SQLSTATE and fields, separated by bars.
    /// </summary>
    internal static string Describe(Exception exception) => exception switch
    {
        PgRemoteException remote => string.Join('|', "remote", remote.SqlState ?? "<null>", remote.Message, remote.Detail ?? "<null>",
            remote.Hint ?? "<null>", remote.Context ?? "<null>"),
        PgException local => string.Join('|', local.GetType().Name, local.SqlState, local.Message, local.Detail ?? "<null>"),
        _ => exception.GetType().Name,
    };

    /// <summary>
    /// Creates 64 KiB of rows for a one-column text table.
    /// </summary>
    internal static byte[] Rows()
    {
        byte[] rows = new byte[64 * 1024];
        rows.AsSpan().Fill((byte)'x');
        for (int end = 1023; end < rows.Length; end += 1024)
        {
            rows[end] = (byte)'\n';
        }

        return rows;
    }

    /// <summary>
    /// Sends a standby status update that confirms everything up to <paramref name="position"/>.
    /// </summary>
    private static void SendStatus(PgReplicationConnection replication, long position)
    {
        Span<byte> update = stackalloc byte[34];
        update[0] = (byte)'r';
        BinaryPrimitives.WriteInt64BigEndian(update[1..], position);
        BinaryPrimitives.WriteInt64BigEndian(update[9..], position);
        BinaryPrimitives.WriteInt64BigEndian(update[17..], position);
        BinaryPrimitives.WriteInt64BigEndian(update[25..], 0);
        update[33] = 0;
        replication.Send(update);
    }

    private static string Format(IReadOnlyList<string?[]> rows)
        => string.Join(';', rows.Select(static row => string.Join('|', row.Select(static value => value ?? "<null>"))));
}
