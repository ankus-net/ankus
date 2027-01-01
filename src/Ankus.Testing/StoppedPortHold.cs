using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Ankus.Testing;

/// <summary>
/// Keeps a stopped server's loopback TCP port bound until the server starts again, so connections to it are refused
/// and the operating system gives the port to no automatic bind or outgoing connection.
/// </summary>
/// <remarks>
/// On Linux and Windows the hold is a bound socket that does not listen. macOS drops a connection attempt that reaches
/// such a socket, so the client waits for its timeout; there the bound socket connects to a private loopback peer,
/// which receives no other connections and still keeps automatic binds off the port. A listener from the same account
/// that allows address reuse can bind beside it, as beside any connection. macOS also refuses the bind while
/// another account's closed connections linger on the port, which keep automatic binds off it meanwhile, so a hold
/// that cannot bind tries again until it succeeds or is released.
/// </remarks>
/// <param name="port">The stopped server's port.</param>
internal sealed class StoppedPortHold(int port) : IDisposable
{
    private static readonly TimeSpan s_retryInterval = TimeSpan.FromMilliseconds(100);
    private readonly Lock _lock = new();
    private Socket? _socket;
    private Socket? _peer;
    private Timer? _retry;
    private bool _released;

    /// <summary>
    /// Gets whether the hold currently has the port bound.
    /// </summary>
    internal bool IsBound
    {
        get
        {
            lock (_lock)
            {
                return _socket is not null;
            }
        }
    }

    /// <summary>
    /// Binds a stopped server's port, or keeps trying while another socket has it.
    /// </summary>
    /// <param name="port">The stopped server's port.</param>
    /// <returns>The hold, which the caller must release.</returns>
    internal static StoppedPortHold Create(int port)
    {
        var hold = new StoppedPortHold(port);
        lock (hold._lock)
        {
            if (!hold.TryBind())
            {
                hold._retry = new Timer(static state => ((StoppedPortHold)state!).Retry(), hold, s_retryInterval, s_retryInterval);
            }
        }

        return hold;
    }

    /// <summary>
    /// Readies the hold for the server's start. Linux lets PostgreSQL bind and listen beside a socket that does not
    /// listen when both allow address reuse, so the hold allows it again and stays until the caller disposes it.
    /// Windows never lets the server bind beside it, and macOS refuses a server run as another account, so there it is
    /// released.
    /// </summary>
    internal void ShareWithServer()
    {
        lock (_lock)
        {
            StopRetrying();
            if (OperatingSystem.IsLinux() && _socket is not null)
            {
                _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            else
            {
                Release();
            }
        }
    }

    /// <summary>
    /// Releases the port and stops any further attempt to bind it.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            StopRetrying();
            Release();
        }
    }

    /// <summary>
    /// Tries the bind again for a hold that could not bind, and stops trying once it succeeds.
    /// </summary>
    private void Retry()
    {
        lock (_lock)
        {
            if (_retry is not null && TryBind())
            {
                StopRetrying();
            }
        }
    }

    /// <summary>
    /// Binds the port unless the hold was released.
    /// </summary>
    /// <returns>Whether the hold now has the port.</returns>
    private bool TryBind()
    {
        if (_released)
        {
            return false;
        }

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Socket? peer = null;
        try
        {
            // .NET binds TCP sockets on Unix with SO_REUSEADDR, so the bind succeeds beside the stopped server's own
            // closed connections.
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            if (OperatingSystem.IsLinux())
            {
                // Linux lets another socket that allows reuse bind and listen beside one that does not listen, until
                // the option is cleared.
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            }
            else if (!OperatingSystem.IsWindows())
            {
                peer = ConnectToPeer(socket);

                // An abortive close frees the port at once, where a graceful one would leave it in TIME_WAIT.
                socket.LingerState = new LingerOption(true, 0);
            }

            _socket = socket;
            _peer = peer;
            return true;
        }
        catch (SocketException)
        {
            peer?.Dispose();
            socket.Dispose();
            return false;
        }
        catch
        {
            peer?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects a bound socket to a loopback peer that accepts only that connection.
    /// </summary>
    /// <param name="socket">The bound socket.</param>
    /// <returns>The peer's end of the connection, which the caller owns.</returns>
    private static Socket ConnectToPeer(Socket socket)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        socket.Connect(listener.LocalEndPoint!);
        return listener.Accept();
    }

    /// <summary>
    /// Stops further binding attempts.
    /// </summary>
    private void StopRetrying()
    {
        _retry?.Dispose();
        _retry = null;
    }

    /// <summary>
    /// Closes the hold's sockets and keeps it from binding again.
    /// </summary>
    private void Release()
    {
        _released = true;
        _socket?.Dispose();
        _socket = null;
        _peer?.Dispose();
        _peer = null;
    }
}
