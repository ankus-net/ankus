using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Ankus.IntegrationTests;

public sealed partial class ReplicationConnectionTests
{
    /// <summary>
    /// Listens on loopback addresses, all on one port, and serves each connection with a script that speaks
    /// PostgreSQL's protocol, so a test can make a server answer a login or a command as no running server would.
    /// </summary>
    /// <param name="listeners">The started listeners.</param>
    /// <param name="script">Serves one connection after its startup message.</param>
    private sealed class FakeServer(TcpListener[] listeners, Func<FakeSession, CancellationToken, Task> script) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        private readonly List<Task> _tasks = [];

        private int _connections;

        /// <summary>
        /// Gets the port every listener uses.
        /// </summary>
        public int Port => ((IPEndPoint)listeners[0].LocalEndpoint).Port;

        /// <summary>
        /// Gets how many connections the server accepted.
        /// </summary>
        public int Connections => Volatile.Read(ref _connections);

        /// <summary>
        /// Listens on each address that accepts a listener, all on one port, and serves connections with the script.
        /// An address that takes no listener, such as ::1 without IPv6, refuses connections as a closed port does.
        /// </summary>
        public static FakeServer Start(Func<FakeSession, CancellationToken, Task> script, params IPAddress[] addresses)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                List<TcpListener> started = [];
                bool taken = false;
                foreach (IPAddress address in addresses)
                {
                    var listener = new TcpListener(address, started.Count > 0 ? ((IPEndPoint)started[0].LocalEndpoint).Port : 0);
                    try
                    {
                        listener.Start();
                        started.Add(listener);
                    }
                    catch (SocketException exception)
                    {
                        listener.Dispose();
                        // Another socket holds the port on this address, so every listener starts again on a new one.
                        taken = exception.SocketErrorCode == SocketError.AddressAlreadyInUse;
                        if (taken)
                        {
                            break;
                        }
                    }
                }

                if (!taken && started.Count > 0)
                {
                    var server = new FakeServer([.. started], script);
                    server.Accept();
                    return server;
                }

                foreach (TcpListener listener in started)
                {
                    listener.Dispose();
                }

                if (!taken)
                {
                    throw new InvalidOperationException("No address accepts a listener.");
                }
            }

            throw new InvalidOperationException("No port was free on every address.");
        }

        /// <summary>
        /// Stops listening, ends the connections and waits for their scripts.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            foreach (TcpListener listener in listeners)
            {
                listener.Dispose();
            }

            Task[] tasks;
            lock (_tasks)
            {
                tasks = [.. _tasks];
            }

            try
            {
                await Task.WhenAll(tasks);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
            {
                // The connections end with the server.
            }

            _stopping.Dispose();
        }

        private void Accept()
        {
            lock (_tasks)
            {
                foreach (TcpListener listener in listeners)
                {
                    _tasks.Add(AcceptAsync(listener));
                }
            }
        }

        private async Task AcceptAsync(TcpListener listener)
        {
            CancellationToken token = _stopping.Token;
            while (!token.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(token);
                Interlocked.Increment(ref _connections);
                lock (_tasks)
                {
                    _tasks.Add(ServeAsync(client, token));
                }
            }
        }

        private async Task ServeAsync(TcpClient client, CancellationToken token)
        {
            using (client)
            {
                var session = new FakeSession(client.GetStream());
                try
                {
                    if (await session.StartAsync(token))
                    {
                        await script(session, token);
                    }
                }
                catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    // The client closed the connection, or the server stopped.
                }
            }
        }
    }

    /// <summary>
    /// One connection to a <see cref="FakeServer"/>, with the protocol messages its scripts send and read.
    /// </summary>
    /// <param name="stream">The connection's stream.</param>
    private sealed class FakeSession(NetworkStream stream)
    {
        private const int SslRequest = 80877103;

        private const int GssEncryptionRequest = 80877104;

        private const int CancelRequest = 80877102;

        /// <summary>
        /// Reads the startup message, refusing SSL and GSSAPI encryption first. Returns false for a cancel request.
        /// </summary>
        public async Task<bool> StartAsync(CancellationToken token)
        {
            for (;;)
            {
                byte[] header = await ReadExactlyAsync(8, token);
                int length = BinaryPrimitives.ReadInt32BigEndian(header);
                int code = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
                _ = await ReadExactlyAsync(length - 8, token);
                if (code is SslRequest or GssEncryptionRequest)
                {
                    await stream.WriteAsync("N"u8.ToArray(), token);
                    continue;
                }

                return code != CancelRequest;
            }
        }

        /// <summary>
        /// Reads messages until a simple query and returns its text, or null when the client terminates or closes the
        /// connection.
        /// </summary>
        public async Task<string?> ReadQueryAsync(CancellationToken token)
        {
            for (;;)
            {
                byte[] header = new byte[5];
                int read = 0;
                while (read < header.Length)
                {
                    int count = await stream.ReadAsync(header.AsMemory(read), token);
                    if (count == 0)
                    {
                        return null;
                    }

                    read += count;
                }

                byte[] body = await ReadExactlyAsync(BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1)) - 4, token);
                if (header[0] == (byte)'X')
                {
                    return null;
                }

                if (header[0] == (byte)'Q')
                {
                    return Encoding.UTF8.GetString(body, 0, body.Length - 1);
                }
            }
        }

        /// <summary>
        /// Sends messages in one write.
        /// </summary>
        public async Task SendAsync(CancellationToken token, params byte[][] messages)
        {
            byte[] buffer = [.. messages.SelectMany(message => message)];
            await stream.WriteAsync(buffer, token);
            await stream.FlushAsync(token);
        }

        /// <summary>
        /// A successful login: authentication, the parameters libpq reads, the cancel key and ReadyForQuery.
        /// </summary>
        public static byte[] Login() =>
        [
            .. Message('R', [0, 0, 0, 0]),
            .. Parameter("server_version", "18.0"),
            .. Parameter("server_encoding", "UTF8"),
            .. Parameter("client_encoding", "UTF8"),
            .. Parameter("DateStyle", "ISO, MDY"),
            .. Parameter("integer_datetimes", "on"),
            .. Parameter("standard_conforming_strings", "on"),
            .. Message('K', [0, 0, 1, 0, 0, 0, 0, 1]),
            .. Ready(),
        ];

        /// <summary>
        /// An error with a SQLSTATE and a message, FATAL unless a severity is given.
        /// </summary>
        public static byte[] Error(string sqlState, string text, string severity = "FATAL") =>
            Message('E', [.. Field('S', severity), .. Field('V', severity), .. Field('C', sqlState), .. Field('M', text), 0]);

        /// <summary>
        /// ReadyForQuery outside a transaction.
        /// </summary>
        public static byte[] Ready() => Message('Z', [(byte)'I']);

        /// <summary>
        /// CommandComplete with a tag.
        /// </summary>
        public static byte[] Complete(string tag) => Message('C', Text(tag));

        /// <summary>
        /// A one-column text result: its RowDescription and a DataRow for each value.
        /// </summary>
        public static byte[] Rows(string column, params string[] values)
        {
            byte[] description = Message('T', [0, 1, .. Text(column), 0, 0, 0, 0, 0, 0, 0, 0, 0, 25, 255, 255, 255, 255, 255, 255, 0, 0]);
            return [.. description, .. values.SelectMany(value => Message('D', [0, 1, .. Length(Encoding.UTF8.GetByteCount(value)), .. Encoding.UTF8.GetBytes(value)]))];
        }

        /// <summary>
        /// CopyOutResponse for one text column.
        /// </summary>
        public static byte[] CopyOut() => Message('H', [0, 0, 1, 0, 0]);

        /// <summary>
        /// CopyBothResponse, which starts streaming, with no columns.
        /// </summary>
        public static byte[] CopyBoth() => Message('W', [0, 0, 0]);

        /// <summary>
        /// CopyData with text.
        /// </summary>
        public static byte[] CopyData(string text) => Message('d', Encoding.UTF8.GetBytes(text));

        /// <summary>
        /// CopyDone.
        /// </summary>
        public static byte[] CopyDone() => Message('c', []);

        private static byte[] Message(char type, byte[] body) => [(byte)type, .. Length(body.Length + 4), .. body];

        private static byte[] Parameter(string name, string value) => Message('S', [.. Text(name), .. Text(value)]);

        private static byte[] Field(char code, string value) => [(byte)code, .. Text(value)];

        private static byte[] Text(string value) => [.. Encoding.UTF8.GetBytes(value), 0];

        private static byte[] Length(int value)
        {
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            return bytes;
        }

        private async Task<byte[]> ReadExactlyAsync(int length, CancellationToken token)
        {
            byte[] buffer = new byte[length];
            await stream.ReadExactlyAsync(buffer, token);
            return buffer;
        }
    }
}
