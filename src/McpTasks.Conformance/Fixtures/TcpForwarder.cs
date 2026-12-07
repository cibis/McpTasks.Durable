using System.Net;
using System.Net.Sockets;

namespace McpTasks.Conformance;

/// <summary>
/// An in-process TCP forwarder between one instance and the database. Closing it drops the open
/// connections and refuses new ones, which cuts the instance off while its process stays alive.
/// </summary>
internal sealed class TcpForwarder : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly HashSet<TcpClient> _connections = [];
    private readonly string _targetHost;
    private readonly int _targetPort;
    private bool _closed;
    private int _accepted;

    public TcpForwarder(string targetHost, int targetPort)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    /// <summary>Whether the forwarder was disposed.</summary>
    public bool IsClosed
    {
        get
        {
            lock (_connections)
            {
                return _closed;
            }
        }
    }

    /// <summary>The number of connections accepted so far, and the number open now.</summary>
    public (int Accepted, int Open) Counts
    {
        get
        {
            lock (_connections)
            {
                return (_accepted, _connections.Count);
            }
        }
    }

    public void Dispose()
    {
        TcpClient[] open;
        lock (_connections)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            open = [.. _connections];
            _connections.Clear();
        }

        _listener.Stop();
        foreach (var connection in open)
        {
            Abort(connection);
        }
    }

    private static void Abort(TcpClient connection)
    {
        try
        {
            // Reset instead of a graceful close, like a network that went away.
            connection.LingerState = new LingerOption(true, 0);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or NullReferenceException)
        {
            // Already closed.
        }

        connection.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient inbound;
            try
            {
                inbound = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            lock (_connections)
            {
                _accepted++;
            }

            _ = ForwardAsync(inbound);
        }
    }

    private async Task ForwardAsync(TcpClient inbound)
    {
        var outbound = new TcpClient();
        try
        {
            if (!Track(inbound) || !Track(outbound))
            {
                return;
            }

            inbound.NoDelay = true;
            outbound.NoDelay = true;
            await outbound.ConnectAsync(_targetHost, _targetPort);
            var upstream = inbound.GetStream().CopyToAsync(outbound.GetStream());
            var downstream = outbound.GetStream().CopyToAsync(inbound.GetStream());
            await await Task.WhenAny(upstream, downstream);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // One side closed the connection.
        }
        finally
        {
            Release(inbound);
            Release(outbound);
        }
    }

    private bool Track(TcpClient connection)
    {
        lock (_connections)
        {
            if (_closed)
            {
                return false;
            }

            _connections.Add(connection);
            return true;
        }
    }

    private void Release(TcpClient connection)
    {
        lock (_connections)
        {
            _connections.Remove(connection);
        }

        connection.Dispose();
    }
}
