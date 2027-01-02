using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Connects this backend to a PostgreSQL server for logical replication and SQL, through the libpq that PostgreSQL's
/// own <c>libpqwalreceiver</c> loads, as the built-in logical replication subscriber connects.
/// </summary>
/// <remarks>
/// The connection is a logical replication connection to the database the connection string names, which also runs
/// ordinary SQL, or an ordinary connection. It belongs to the backend that opened it, outlives transactions, and closes
/// when disposed or when the backend exits. Every wait watches the socket and this backend's latch, so a canceled
/// statement, <c>statement_timeout</c> or a terminated backend ends it with the usual PostgreSQL error, and a background
/// worker asked to stop gets <see cref="OperationCanceledException"/>. Looking up a host name while connecting blocks
/// and can't be interrupted, as in libpq; a <c>hostaddr</c> in the connection string avoids the lookup. A failed
/// command on the server throws <see cref="PgRemoteException"/>, leaves this backend's transaction untouched and keeps
/// the connection usable. A timeout, a stop, a lost connection or an error raised in this backend while the connection
/// is in use closes it; later calls other than <see cref="Dispose"/> then throw <see cref="InvalidOperationException"/>.
/// A <see cref="Receive"/> that times out leaves the connection open.
/// </remarks>
public sealed unsafe class PgReplicationConnection : IDisposable
{
    private const int MaximumParameters = 65535;

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly int _thread = Environment.CurrentManagedThreadId;

    private nint _id;

    private bool _closed;

    private byte[] _message = new byte[256];

    private PgReplicationConnection(nint id, int serverVersion)
    {
        _id = id;
        ServerVersion = serverVersion;
    }

    /// <summary>
    /// Gets the server's version number, such as 180006 for PostgreSQL 18.6.
    /// </summary>
    public int ServerVersion { get; }

    /// <summary>
    /// Opens a logical replication connection.
    /// </summary>
    /// <param name="connectionString">A libpq connection string naming the server and database.</param>
    /// <param name="applicationName">The name the server shows for this connection, such as in
    /// <c>pg_stat_replication</c>.</param>
    /// <returns>The open connection.</returns>
    /// <exception cref="PgException">The server cannot be reached or rejects the connection.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop.</exception>
    public static PgReplicationConnection Connect(string connectionString, string applicationName)
        => Connect(connectionString, applicationName, replication: true);

    /// <summary>
    /// Opens a logical replication connection, or an ordinary connection for SQL and copies.
    /// </summary>
    /// <param name="connectionString">A libpq connection string naming the server and database. Its hosts are tried as
    /// libpq tries them: a failed or timed-out connect goes on to the next address, a server that is starting up or
    /// doesn't match <c>target_session_attrs</c> to the next host, and a rejected login ends the connect. Its
    /// <c>connect_timeout</c> limits each address, as libpq's own connect does.</param>
    /// <param name="applicationName">The name the server shows for this connection, such as in
    /// <c>pg_stat_activity</c>.</param>
    /// <param name="replication">Whether to open a logical replication connection. An ordinary connection needs no
    /// <c>REPLICATION</c> attribute and no WAL sender; it runs SQL and <c>COPY</c> but not replication commands.</param>
    /// <returns>The open connection.</returns>
    /// <exception cref="PgException">The server cannot be reached or rejects the connection.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop.</exception>
    public static PgReplicationConnection Connect(string connectionString, string applicationName, bool replication)
    {
        byte[] connection = Encode(connectionString, nameof(connectionString));
        byte[] application = Encode(applicationName, nameof(applicationName));
        NativeMemoryResult result;
        fixed (byte* connectionAddress = connection, applicationAddress = application)
        {
            NativeMemoryRequest request = new()
            {
                _operation = NativeMemoryOperation.Replication,
                _flags = 1,
                _pointer = (nint)connectionAddress,
                _data = (nint)applicationAddress,
                _value = replication ? 0 : 1,
            };
            NativeMemoryContext.Invoke(ref request, out result);
        }

        if (result._context == 0)
        {
            ReadOnlySpan<byte> payload = Payload(result);
            int status = ReadInt(ref payload);
            throw status == 7
                ? new OperationCanceledException("The background worker was asked to stop while the connection was opening.")
                : Local(ref payload);
        }

        return new PgReplicationConnection(result._context, checked((int)result._value));
    }

    /// <summary>
    /// Runs a command that returns no rows, such as <c>SET</c>, <c>BEGIN</c> or <c>DROP_REPLICATION_SLOT</c>.
    /// </summary>
    /// <param name="command">The command text.</param>
    /// <exception cref="PgRemoteException">The command failed on the server.</exception>
    /// <exception cref="PgException">The command returned rows or started a copy, or the connection failed.</exception>
    public void Execute(string command) => Execute(command, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Runs a command that returns no rows, with bind parameters, waiting up to <paramref name="timeout"/> for it.
    /// </summary>
    /// <param name="command">The command text, which refers to parameters as <c>$1</c>, <c>$2</c> and so on.</param>
    /// <param name="timeout">How long to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <param name="parameters">The bind parameters. With any, the command is one statement sent with the extended
    /// query protocol, which only an ordinary connection accepts.</param>
    /// <exception cref="PgRemoteException">The command failed on the server.</exception>
    /// <exception cref="PgException">The command returned rows or started a copy, or the connection failed.</exception>
    /// <exception cref="TimeoutException">The command did not finish in time; the connection is closed.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop; the connection is
    /// closed.</exception>
    public void Execute(string command, TimeSpan timeout, params ReadOnlySpan<PgReplicationParameter> parameters)
    {
        ReadOnlySpan<byte> payload = Run(command, 0, timeout, parameters, binary: false, out int status);
        if (status == 2)
        {
            throw InvalidResponse(0, ReadInt(ref payload));
        }

        if (status != 1)
        {
            throw new PgException(PgSqlStates.ProtocolViolation, $"The replication command returned status {status}; a completed command was expected.");
        }
    }

    /// <summary>
    /// Runs a query and returns its rows as text, as the server formats each value.
    /// </summary>
    /// <param name="query">The query text, such as <c>SELECT</c>, <c>IDENTIFY_SYSTEM</c> or
    /// <c>CREATE_REPLICATION_SLOT</c>.</param>
    /// <param name="columns">The number of columns the query returns; a different number is an error.</param>
    /// <returns>Each row's values, with null for SQL NULL.</returns>
    /// <exception cref="PgRemoteException">The query failed on the server.</exception>
    /// <exception cref="PgException">The query returned another number of columns, or the connection failed.</exception>
    public IReadOnlyList<string?[]> Query(string query, int columns) => Query(query, columns, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Runs a query with bind parameters and returns its rows as text, waiting up to <paramref name="timeout"/>.
    /// </summary>
    /// <param name="query">The query text, which refers to parameters as <c>$1</c>, <c>$2</c> and so on.</param>
    /// <param name="columns">The number of columns the query returns; a different number is an error.</param>
    /// <param name="timeout">How long to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <param name="parameters">The bind parameters. With any, the query is one statement sent with the extended
    /// query protocol, which only an ordinary connection accepts.</param>
    /// <returns>Each row's values, with null for SQL NULL.</returns>
    /// <exception cref="PgRemoteException">The query failed on the server.</exception>
    /// <exception cref="PgException">The query returned another number of columns, or the connection failed.</exception>
    /// <exception cref="TimeoutException">The query did not finish in time; the connection is closed.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop; the connection is
    /// closed.</exception>
    public IReadOnlyList<string?[]> Query(string query, int columns, TimeSpan timeout,
        params ReadOnlySpan<PgReplicationParameter> parameters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ReadOnlySpan<byte> payload = Run(query, columns, timeout, parameters, binary: false, out int status);
        int count = Rows(status, columns, ref payload);
        string?[][] rows = new string?[count][];
        for (int row = 0; row < count; row++)
        {
            string?[] values = new string?[columns];
            for (int column = 0; column < columns; column++)
            {
                values[column] = ReadText(ref payload);
            }

            rows[row] = values;
        }

        return Array.AsReadOnly(rows);
    }

    /// <summary>
    /// Runs a query with bind parameters and returns its rows in binary format, waiting up to
    /// <paramref name="timeout"/>.
    /// </summary>
    /// <param name="query">The query text, which refers to parameters as <c>$1</c>, <c>$2</c> and so on.</param>
    /// <param name="columns">The number of columns the query returns; a different number is an error.</param>
    /// <param name="timeout">How long to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <param name="parameters">The bind parameters.</param>
    /// <returns>Each row's values in their types' binary format, such as a <c>bytea</c> value's bytes, with null for
    /// SQL NULL.</returns>
    /// <exception cref="PgRemoteException">The query failed on the server.</exception>
    /// <exception cref="PgException">The query returned another number of columns, or the connection failed.</exception>
    /// <exception cref="TimeoutException">The query did not finish in time; the connection is closed.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop; the connection is
    /// closed.</exception>
    /// <remarks>
    /// The query is one statement sent with the extended query protocol, which only an ordinary connection accepts.
    /// </remarks>
    public IReadOnlyList<byte[]?[]> QueryBinary(string query, int columns, TimeSpan timeout,
        params ReadOnlySpan<PgReplicationParameter> parameters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ReadOnlySpan<byte> payload = Run(query, columns, timeout, parameters, binary: true, out int status);
        int count = Rows(status, columns, ref payload);
        byte[]?[][] rows = new byte[]?[count][];
        for (int row = 0; row < count; row++)
        {
            byte[]?[] values = new byte[]?[columns];
            for (int column = 0; column < columns; column++)
            {
                values[column] = ReadBytes(ref payload);
            }

            rows[row] = values;
        }

        return Array.AsReadOnly(rows);
    }

    /// <summary>
    /// Starts a copy: <c>COPY ... TO STDOUT</c>, whose rows <see cref="Receive"/> then returns,
    /// <c>COPY ... FROM STDIN</c>, whose rows <see cref="Send(ReadOnlySpan{byte})"/> sends until <see cref="EndCopy()"/>,
    /// or <c>START_REPLICATION</c>, which streams changes and accepts <see cref="Send(ReadOnlySpan{byte})"/>.
    /// </summary>
    /// <param name="command">The command text.</param>
    /// <exception cref="PgRemoteException">The command failed on the server.</exception>
    /// <exception cref="PgException">The command did not start a copy, or the connection failed.</exception>
    public void StartCopy(string command) => StartCopy(command, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Starts a copy, waiting up to <paramref name="timeout"/> for the server to begin it.
    /// </summary>
    /// <param name="command">The command text.</param>
    /// <param name="timeout">How long to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <exception cref="PgRemoteException">The command failed on the server.</exception>
    /// <exception cref="PgException">The command did not start a copy, or the connection failed.</exception>
    /// <exception cref="TimeoutException">The copy did not start in time; the connection is closed.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop; the connection is
    /// closed.</exception>
    public void StartCopy(string command, TimeSpan timeout)
    {
        _ = Run(command, 0, timeout, [], binary: false, out int status);
        if (status is not (3 or 4 or 5))
        {
            throw new PgException(PgSqlStates.ProtocolViolation, $"The replication command returned status {status}; a copy was expected.");
        }
    }

    /// <summary>
    /// Receives the next message of a copy, waiting up to <paramref name="timeout"/> for one.
    /// </summary>
    /// <param name="timeout">How long to wait, <see cref="TimeSpan.Zero"/> to only check, or
    /// <see cref="Timeout.InfiniteTimeSpan"/> to wait until a message arrives or the latch is set.</param>
    /// <param name="message">The message, valid until the connection's next call.</param>
    /// <returns>Whether a message arrived, the wait timed out, the latch woke it, or the copy ended. A wait that times
    /// out leaves the connection open, also after the copy's data has ended while the server's result for the command
    /// is still due; the next call picks it up.</returns>
    /// <exception cref="PgRemoteException">The copy failed on the server.</exception>
    /// <exception cref="PgException">The connection failed, or the query was canceled.</exception>
    /// <exception cref="InvalidOperationException">No copy that sends data is in progress.</exception>
    public PgReplicationReceiveStatus Receive(TimeSpan timeout, out ReadOnlySpan<byte> message)
    {
        long milliseconds = timeout == Timeout.InfiniteTimeSpan ? -1 : (long)timeout.TotalMilliseconds;
        if (milliseconds is < -1 or > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.Replication,
            _flags = 3,
            _context = OpenId,
            _value = (nint)milliseconds,
        };
        NativeMemoryResult result = Invoke(ref request);
        message = default;
        if (result._value == -1)
        {
            return PgReplicationReceiveStatus.Ended;
        }

        if (result._value == -2)
        {
            ReadOnlySpan<byte> payload = Payload(result);
            throw Failure(ReadInt(ref payload), ref payload);
        }

        if (result._value == -3)
        {
            throw new InvalidOperationException("No copy that sends data is in progress.");
        }

        if (result._value == 0)
        {
            return result._context == 1 ? PgReplicationReceiveStatus.Woken : PgReplicationReceiveStatus.TimedOut;
        }

        int length = checked((int)result._value);
        if (length > _message.Length)
        {
            _message = new byte[Math.Max(length, _message.Length * 2)];
        }

        // The server's buffer is freed by the connection's next call, so the message is copied first.
        new ReadOnlySpan<byte>((void*)result._data, length).CopyTo(_message);
        message = _message.AsSpan(0, length);
        return PgReplicationReceiveStatus.Message;
    }

    /// <summary>
    /// Sends a message during a copy, such as rows of a <c>COPY ... FROM STDIN</c> or a standby status update, and
    /// waits until it is sent.
    /// </summary>
    /// <param name="message">The message bytes.</param>
    /// <exception cref="PgRemoteException">The server's error ended the copy; the connection stays open.</exception>
    /// <exception cref="PgException">The connection failed.</exception>
    /// <exception cref="InvalidOperationException">No copy that accepts data is in progress.</exception>
    public void Send(ReadOnlySpan<byte> message) => Send(message, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Sends a message during a copy and waits up to <paramref name="timeout"/> until it is sent.
    /// </summary>
    /// <param name="message">The message bytes. Rows of a text <c>COPY</c> each end with a newline, and one message
    /// may hold many rows.</param>
    /// <param name="timeout">How long to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <exception cref="PgRemoteException">The server's error ended the copy, which a <see cref="Receive"/> that
    /// timed out or woke had not reported yet; the connection stays open.</exception>
    /// <exception cref="PgException">The connection failed.</exception>
    /// <exception cref="TimeoutException">The server did not read the message in time; the connection is
    /// closed.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop; the connection is
    /// closed.</exception>
    /// <exception cref="InvalidOperationException">No copy that accepts data is in progress.</exception>
    public void Send(ReadOnlySpan<byte> message, TimeSpan timeout)
    {
        nint milliseconds = Milliseconds(timeout, nameof(timeout));
        fixed (byte* address = message)
        {
            byte empty = 0;
            NativeMemoryRequest request = new()
            {
                _operation = NativeMemoryOperation.Replication,
                _flags = 4,
                _context = OpenId,
                _data = address == null ? (nint)(&empty) : (nint)address,
                _length = (nuint)message.Length,
                _value = milliseconds,
            };
            NativeMemoryResult result = Invoke(ref request);
            Completed(result, "No copy that accepts data is in progress.");
        }
    }

    /// <summary>
    /// Ends a <c>COPY ... FROM STDIN</c> started with <see cref="StartCopy(string)"/> and returns the server's command
    /// tag, such as <c>COPY 3</c>.
    /// </summary>
    /// <returns>The command tag.</returns>
    /// <exception cref="PgRemoteException">The copy failed on the server, such as for a row it rejected.</exception>
    /// <exception cref="PgException">The connection failed.</exception>
    /// <exception cref="InvalidOperationException">No <c>COPY ... FROM STDIN</c> is in progress.</exception>
    public string EndCopy() => EndCopy(Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Ends a <c>COPY ... FROM STDIN</c>, waiting up to <paramref name="timeout"/> for the server to finish it, and
    /// returns the server's command tag, such as <c>COPY 3</c>.
    /// </summary>
    /// <param name="timeout">How long to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <returns>The command tag.</returns>
    /// <exception cref="PgRemoteException">The copy failed on the server, such as for a row it rejected.</exception>
    /// <exception cref="PgException">The connection failed.</exception>
    /// <exception cref="TimeoutException">The copy did not finish in time; the connection is closed.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop; the connection is
    /// closed.</exception>
    /// <exception cref="InvalidOperationException">No <c>COPY ... FROM STDIN</c> is in progress.</exception>
    public string EndCopy(TimeSpan timeout)
    {
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.Replication,
            _flags = 8,
            _context = OpenId,
            _value = Milliseconds(timeout, nameof(timeout)),
        };
        NativeMemoryResult result = Invoke(ref request);
        if (result._value == 2)
        {
            throw new InvalidOperationException("No COPY ... FROM STDIN is in progress.");
        }

        ReadOnlySpan<byte> payload = Outcome(result, out int status);
        if (status != 1)
        {
            throw new PgException(PgSqlStates.ProtocolViolation, $"The copy ended with status {status}; a completed command was expected.");
        }

        return ReadText(ref payload) ?? string.Empty;
    }

    /// <summary>
    /// Reads the rows of a <c>COPY ... TO STDOUT</c> started with <see cref="StartCopy(string)"/> into a local table, as
    /// the built-in subscriber's table synchronization does.
    /// </summary>
    /// <param name="relationOid">The local table's OID.</param>
    /// <param name="columns">The table's columns that receive the copy's columns, in order, or null for all of them.</param>
    /// <returns>The number of rows copied.</returns>
    /// <remarks>
    /// The copy must use COPY's text format. The rows go through PostgreSQL's own <c>COPY FROM</c>, which checks
    /// constraints, fills indexes, routes rows to partitions and fires triggers as <c>session_replication_role</c>
    /// selects. It needs <c>INSERT</c> on the table and, like the built-in subscriber, refuses a table whose row-level
    /// security applies to the user. The connection runs commands again afterward. A failed copy raises its error in
    /// this backend and closes the connection.
    /// </remarks>
    /// <exception cref="PgException">A row is rejected, the user lacks the privilege, or the connection failed.</exception>
    /// <exception cref="InvalidOperationException">No <c>COPY ... TO STDOUT</c> is in progress.</exception>
    public long CopyInto(uint relationOid, IReadOnlyList<string>? columns = null)
    {
        byte[]? names = null;
        if (columns is { Count: > 0 })
        {
            int size = 0;
            byte[][] encoded = new byte[columns.Count][];
            for (int index = 0; index < columns.Count; index++)
            {
                encoded[index] = Encode(columns[index], nameof(columns));
                size += encoded[index].Length;
            }

            names = new byte[size];
            int offset = 0;
            foreach (byte[] name in encoded)
            {
                name.CopyTo(names, offset);
                offset += name.Length;
            }
        }

        fixed (byte* address = names)
        {
            NativeMemoryRequest request = new()
            {
                _operation = NativeMemoryOperation.Replication,
                _flags = 7,
                _context = OpenId,
                _other = (nint)relationOid,
                _data = (nint)address,
                _value = columns?.Count ?? 0,
            };
            NativeMemoryResult result = Invoke(ref request);
            if (result._context == 1)
            {
                throw new InvalidOperationException("No COPY ... TO STDOUT is in progress.");
            }

            return checked((long)(ulong)result._value);
        }
    }

    /// <summary>
    /// Ends a streaming copy started with <c>START_REPLICATION</c>, so the connection runs commands again.
    /// </summary>
    /// <exception cref="PgRemoteException">The server's error ended the stream; the connection stays open.</exception>
    /// <exception cref="PgException">The connection failed.</exception>
    /// <exception cref="InvalidOperationException">No streaming copy is in progress.</exception>
    public void EndStreaming() => EndStreaming(Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Ends a streaming copy, waiting up to <paramref name="timeout"/> for the server to finish it.
    /// </summary>
    /// <param name="timeout">How long to wait, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <exception cref="PgRemoteException">The server's error ended the stream, which a <see cref="Receive"/> that
    /// timed out or woke had not reported yet; the connection stays open.</exception>
    /// <exception cref="PgException">The connection failed.</exception>
    /// <exception cref="TimeoutException">The stream did not end in time; the connection is closed.</exception>
    /// <exception cref="OperationCanceledException">The background worker was asked to stop; the connection is
    /// closed.</exception>
    /// <exception cref="InvalidOperationException">No streaming copy is in progress.</exception>
    public void EndStreaming(TimeSpan timeout)
    {
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.Replication,
            _flags = 5,
            _context = OpenId,
            _value = Milliseconds(timeout, nameof(timeout)),
        };
        NativeMemoryResult result = Invoke(ref request);
        Completed(result, "No streaming copy is in progress.");
    }

    /// <summary>
    /// Closes the connection.
    /// </summary>
    public void Dispose()
    {
        if (_id == 0)
        {
            return;
        }

        NativeMemoryRequest request = new() { _operation = NativeMemoryOperation.Replication, _flags = 6, _context = Id };
        _id = 0;
        NativeMemoryContext.Invoke(ref request, out _);
    }

    private nint Id
    {
        get
        {
            ObjectDisposedException.ThrowIf(_id == 0, this);
            if (Environment.CurrentManagedThreadId != _thread)
            {
                throw new InvalidOperationException("A replication connection belongs to the backend thread that opened it.");
            }

            return _id;
        }
    }

    private nint OpenId
    {
        get
        {
            nint id = Id;
            if (_closed)
            {
                throw new InvalidOperationException("The connection was closed by an earlier timeout, stop or failure.");
            }

            return id;
        }
    }

    /// <summary>
    /// Calls the native operation. A PostgreSQL error raised during it has closed the connection.
    /// </summary>
    private NativeMemoryResult Invoke(ref NativeMemoryRequest request)
    {
        bool completed = false;
        try
        {
            NativeMemoryContext.Invoke(ref request, out NativeMemoryResult result);
            completed = true;
            return result;
        }
        finally
        {
            if (!completed)
            {
                _closed = true;
            }
        }
    }

    /// <summary>
    /// Runs one command and returns its status, with a remote failure thrown and the rest of the result borrowed.
    /// </summary>
    private ReadOnlySpan<byte> Run(string text, int columns, TimeSpan timeout, ReadOnlySpan<PgReplicationParameter> parameters,
        bool binary, out int status)
    {
        nint milliseconds = Milliseconds(timeout, nameof(timeout));
        byte[] encoded = Encode(text, nameof(text));
        byte[]? block = Parameters(parameters, binary);
        NativeMemoryResult result;
        fixed (byte* address = encoded, blockAddress = block)
        {
            NativeMemoryRequest request = new()
            {
                _operation = NativeMemoryOperation.Replication,
                _flags = 2,
                _context = OpenId,
                _pointer = (nint)address,
                _value = columns,
                _other = milliseconds,
                _data = (nint)blockAddress,
                _length = (nuint)(block?.Length ?? 0),
            };
            result = Invoke(ref request);
        }

        return Outcome(result, out status);
    }

    /// <summary>
    /// Reads a call's outcome and throws its failure.
    /// </summary>
    private ReadOnlySpan<byte> Outcome(NativeMemoryResult result, out int status)
    {
        ReadOnlySpan<byte> payload = Payload(result);
        status = ReadInt(ref payload);
        if (status is 0 or >= 6)
        {
            throw Failure(status, ref payload);
        }

        return payload;
    }

    /// <summary>
    /// Checks the result of a call that returns 0 when it completed, 1 with a failure and 2 when the connection is not
    /// in the state the call needs.
    /// </summary>
    private void Completed(NativeMemoryResult result, string state)
    {
        if (result._value == 2)
        {
            throw new InvalidOperationException(state);
        }

        if (result._value != 0)
        {
            ReadOnlySpan<byte> payload = Payload(result);
            throw Failure(ReadInt(ref payload), ref payload);
        }
    }

    /// <summary>
    /// Creates the exception for a failed outcome. Timeouts, stops and local failures have closed the connection.
    /// </summary>
    private Exception Failure(int status, ref ReadOnlySpan<byte> payload)
    {
        if (status != 0)
        {
            _closed = true;
        }

        return status switch
        {
            0 => Remote(ref payload),
            6 => new TimeoutException("The replication connection's call did not finish in time, so the connection was closed."),
            7 => new OperationCanceledException("The background worker was asked to stop, so the replication connection was closed."),
            8 => Local(ref payload),
            _ => new PgException(PgSqlStates.ProtocolViolation, $"The replication connection returned status {status}."),
        };
    }

    private static PgRemoteException Remote(ref ReadOnlySpan<byte> payload)
    {
        string? sqlState = ReadText(ref payload);
        string message = (ReadText(ref payload) ?? "The command failed on the server.").TrimEnd();
        return new PgRemoteException(sqlState, message)
        {
            Detail = ReadText(ref payload),
            Hint = ReadText(ref payload),
            Context = ReadText(ref payload),
        };
    }

    private static PgException Local(ref ReadOnlySpan<byte> payload)
    {
        string sqlState = ReadText(ref payload) ?? PgSqlStates.ConnectionFailure;
        string message = (ReadText(ref payload) ?? "The connection failed.").TrimEnd();
        string? detail = ReadText(ref payload);
        string? hint = ReadText(ref payload);
        return new PgException(sqlState, message, detail, hint) { Context = ReadText(ref payload) };
    }

    /// <summary>
    /// Reads the row count of a query's result, after checking its column count as <c>libpqrcv_processTuples</c> does.
    /// </summary>
    private static int Rows(int status, int columns, ref ReadOnlySpan<byte> payload)
    {
        if (status == 1)
        {
            return 0;
        }

        if (status != 2)
        {
            throw new PgException(PgSqlStates.ProtocolViolation, $"The replication query returned status {status}; a row result was expected.");
        }

        int width = ReadInt(ref payload);
        if (width != columns)
        {
            throw InvalidResponse(columns, width);
        }

        int count = ReadInt(ref payload);
        if (count < 0)
        {
            throw new InvalidOperationException("Invalid replication query result.");
        }

        return count;
    }

    private static PgException InvalidResponse(int expected, int actual)
        => new(PgSqlStates.ProtocolViolation, "invalid query response", $"Expected {expected} fields, got {actual} fields.");

    private static ReadOnlySpan<byte> Payload(NativeMemoryResult result)
        => new((void*)result._data, checked((int)result._length));

    /// <summary>
    /// Converts a call's timeout to whole milliseconds, rounding up, or -1 for none.
    /// </summary>
    internal static nint Milliseconds(TimeSpan timeout, string name)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            return -1;
        }

        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(name, timeout, "The timeout must be positive and at most int.MaxValue milliseconds, or infinite.");
        }

        return (nint)Math.Ceiling(timeout.TotalMilliseconds);
    }

    /// <summary>
    /// Writes the parameter block the native command reads: the count and result format, then each parameter's type,
    /// format and length, -1 for NULL, followed by its bytes, which text also ends with a zero byte.
    /// </summary>
    internal static byte[]? Parameters(ReadOnlySpan<PgReplicationParameter> parameters, bool binary)
    {
        if (parameters.Length == 0 && !binary)
        {
            return null;
        }

        if (parameters.Length > MaximumParameters)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), parameters.Length, "A command takes at most 65535 parameters.");
        }

        int size = 2 * sizeof(int);
        foreach (PgReplicationParameter parameter in parameters)
        {
            if (parameter.TextValue?.Contains('\0', StringComparison.Ordinal) == true)
            {
                throw new ArgumentException("A text parameter cannot contain a zero character.", nameof(parameters));
            }

            size = checked(size + (3 * sizeof(int)) + Length(parameter));
        }

        byte[] block = new byte[size];
        Span<byte> output = block;
        MemoryMarshal.Write(output, parameters.Length);
        MemoryMarshal.Write(output[sizeof(int)..], binary ? 1 : 0);
        output = output[(2 * sizeof(int))..];
        foreach (PgReplicationParameter parameter in parameters)
        {
            int length = parameter.IsNull ? -1 : parameter.IsBinary ? parameter.BinaryValue.Length : s_utf8.GetByteCount(parameter.TextValue!);
            MemoryMarshal.Write(output, parameter.TypeOid);
            MemoryMarshal.Write(output[sizeof(int)..], parameter.IsBinary ? 1 : 0);
            MemoryMarshal.Write(output[(2 * sizeof(int))..], length);
            output = output[(3 * sizeof(int))..];
            if (parameter.IsNull)
            {
                continue;
            }

            if (parameter.IsBinary)
            {
                parameter.BinaryValue.Span.CopyTo(output);
                output = output[length..];
            }
            else
            {
                _ = s_utf8.GetBytes(parameter.TextValue, output);
                output = output[(length + 1)..];
            }
        }

        return block;
    }

    private static int Length(PgReplicationParameter parameter)
    {
        if (parameter.IsNull)
        {
            return 0;
        }

        if (parameter.IsBinary)
        {
            return parameter.BinaryValue.Length;
        }

        return checked(s_utf8.GetByteCount(parameter.TextValue!) + 1);
    }

    private static byte[] Encode(string value, string name)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Replication text cannot contain a zero character.", name);
        }

        byte[] bytes = new byte[s_utf8.GetByteCount(value) + 1];
        s_utf8.GetBytes(value, bytes);
        return bytes;
    }

    private static int ReadInt(ref ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
        {
            throw new InvalidOperationException("Truncated replication result.");
        }

        int value = BinaryPrimitives.ReadInt32BigEndian(payload);
        payload = payload[4..];
        return value;
    }

    private static ReadOnlySpan<byte> ReadSpan(ref ReadOnlySpan<byte> payload, out bool isNull)
    {
        int length = ReadInt(ref payload);
        isNull = length == -1;
        if (isNull)
        {
            return default;
        }

        if (length < 0 || length > payload.Length)
        {
            throw new InvalidOperationException("Truncated replication result.");
        }

        ReadOnlySpan<byte> value = payload[..length];
        payload = payload[length..];
        return value;
    }

    private static string? ReadText(ref ReadOnlySpan<byte> payload)
    {
        ReadOnlySpan<byte> value = ReadSpan(ref payload, out bool isNull);
        return isNull ? null : s_utf8.GetString(value);
    }

    private static byte[]? ReadBytes(ref ReadOnlySpan<byte> payload)
    {
        ReadOnlySpan<byte> value = ReadSpan(ref payload, out bool isNull);
        return isNull ? null : value.ToArray();
    }
}
