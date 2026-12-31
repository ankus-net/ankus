using System;
using System.Net;
using System.Net.Sockets;

namespace Ankus.Testing;

/// <summary>
/// Holds a requested or operating-system-assigned loopback TCP port during cluster initialization, or the port of a
/// stopped server until it starts again. The required release before PostgreSQL binds can race other processes;
/// startup handles that collision.
/// </summary>
internal sealed class PortReservation : IDisposable
{
    private TcpListener? _listener;
    private Socket? _socket;

    private PortReservation(TcpListener listener, int port)
    {
        _listener = listener;
        Port = port;
    }

    private PortReservation(Socket socket, int port)
    {
        _socket = socket;
        Port = port;
    }

    /// <summary>
    /// Gets the reserved TCP port.
    /// </summary>
    internal int Port { get; }

    /// <summary>
    /// Reserves an IPv4 loopback port on the current operating system.
    /// </summary>
    /// <param name="port">The requested port, or zero for an operating-system-assigned port.</param>
    /// <returns>A reservation that owns the listening socket.</returns>
    internal static PortReservation Create(int port = 0)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return new PortReservation(listener, ((IPEndPoint)listener.LocalEndpoint).Port);
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    /// <summary>
    /// Binds a stopped server's loopback port without listening, so connections to it are refused and the operating
    /// system assigns it to no automatic bind or outgoing connection.
    /// </summary>
    /// <param name="port">The stopped server's port.</param>
    /// <returns>The hold, or null when another socket already has the port.</returns>
    internal static PortReservation? Hold(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            if (!OperatingSystem.IsWindows())
            {
                // .NET binds TCP sockets on Unix with SO_REUSEADDR, so the bind succeeds beside the stopped server's
                // TIME_WAIT connections. Linux also lets another such socket bind and listen beside one that is not
                // listening, until the option is cleared.
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            }

            return new PortReservation(socket, port);
        }
        catch (SocketException)
        {
            socket.Dispose();
            return null;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Readies a hold for the server's start. Linux lets PostgreSQL bind and listen beside a socket that does not listen
    /// when both allow address reuse, so the hold allows it again and stays until the caller disposes it. On macOS and
    /// Windows the server cannot bind beside it, so it is released.
    /// </summary>
    internal void ShareWithServer()
    {
        if (OperatingSystem.IsLinux() && _socket is not null)
        {
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        }
        else
        {
            Dispose();
        }
    }

    /// <summary>
    /// Transfers the bound listener to a contention test without reopening a port-allocation race.
    /// </summary>
    /// <returns>The listener, which the caller must stop after the competing startup completes.</returns>
    internal TcpListener TakeListener()
    {
        ObjectDisposedException.ThrowIf(_listener is null, this);
        TcpListener listener = _listener;
        _listener = null;
        return listener;
    }

    /// <summary>
    /// Releases the owned socket so PostgreSQL can bind the reserved port.
    /// A transferred listener remains owned by its recipient.
    /// </summary>
    public void Dispose()
    {
        _listener?.Stop();
        _listener = null;
        _socket?.Dispose();
        _socket = null;
    }
}
