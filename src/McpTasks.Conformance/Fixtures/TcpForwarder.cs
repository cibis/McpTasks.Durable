using System.Net;
using System.Net.Sockets;

namespace McpTasks.Conformance;

/// <summary>
/// An in-process TCP forwarder between one instance and the database. Closing it drops the open
/// connections and refuses new ones, which cuts the instance off while its process stays alive.
/// </summary>
internal sealed class TcpForwarder : IDisposable
{
    private readonly TcpListener _listener;
    private readonly HashSet<TcpClient> _connections = [];
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly Queue<AcceptEntry> _log = new();
    private bool _closed;
    private int _accepted;

    /// <summary>
    /// Listens on <paramref name="address"/> (127.0.0.1 when null). When that address cannot be bound
    /// (<see cref="SocketError.AddressNotAvailable"/>), 127.0.0.1 is used and <see cref="FellBack"/> is set.
    /// </summary>
    public TcpForwarder(string targetHost, int targetPort, IPAddress? address = null)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        var listener = new TcpListener(address ?? IPAddress.Loopback, 0);
        try
        {
            listener.Start();
        }
        catch (SocketException error) when (address is not null && !address.Equals(IPAddress.Loopback)
            && error.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            listener.Stop();
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            FellBack = true;
        }

        _listener = listener;
        Address = ((IPEndPoint)_listener.LocalEndpoint).Address;
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    /// <summary>The loopback address the forwarder listens on.</summary>
    public IPAddress Address { get; }

    /// <summary>Whether the requested address could not be bound and 127.0.0.1 is used instead.</summary>
    public bool FellBack { get; }

    /// <summary>When the forwarder was created (UTC).</summary>
    public DateTime CreatedAt { get; } = DateTime.UtcNow;

    /// <summary>When the forwarder was disposed (UTC), if it was.</summary>
    public DateTime? CutAt { get; private set; }

    /// <summary>The local port of the upstream side, for the target.</summary>
    public int TargetPort => _targetPort;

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
            CutAt = DateTime.UtcNow;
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

            var entry = new AcceptEntry { AcceptedAt = DateTime.UtcNow };
            try
            {
                entry.ClientEndpoint = inbound.Client.RemoteEndPoint?.ToString() ?? "?";
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
                entry.ClientEndpoint = "?";
            }

            lock (_connections)
            {
                _accepted++;
                _log.Enqueue(entry);
                while (_log.Count > 100)
                {
                    _log.Dequeue();
                }
            }

            _ = ForwardAsync(inbound, entry);
        }
    }

    private async Task ForwardAsync(TcpClient inbound, AcceptEntry entry)
    {
        var outbound = new TcpClient();
        try
        {
            if (!Track(inbound) || !Track(outbound))
            {
                entry.Result = "not tracked (forwarder already closed)";
                return;
            }

            inbound.NoDelay = true;
            outbound.NoDelay = true;
            entry.ConnectStartedAt = DateTime.UtcNow;
            try
            {
                await outbound.ConnectAsync(_targetHost, _targetPort);
                entry.Result = "upstream connected";
                entry.UpstreamEndpoint = outbound.Client.LocalEndPoint?.ToString();
            }
            catch (Exception error)
            {
                entry.Result = $"upstream connect failed: {error.GetType().Name} {error.Message}";
                throw;
            }

            entry.ConnectedAt = DateTime.UtcNow;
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
            entry.ClosedAt = DateTime.UtcNow;
            Release(inbound);
            Release(outbound);
        }
    }

    /// <summary>The last accepted connections, oldest first, with times relative to the cut if there was one.</summary>
    public string DescribeLog()
    {
        AcceptEntry[] entries;
        lock (_connections)
        {
            entries = [.. _log];
        }

        var text = new System.Text.StringBuilder();
        foreach (var e in entries)
        {
            text.Append("      accepted ").Append(Format(e.AcceptedAt))
                .Append(Relative(e.AcceptedAt))
                .Append(" from ").Append(e.ClientEndpoint)
                .Append("; upstream connect started ").Append(Format(e.ConnectStartedAt))
                .Append(", done ").Append(Format(e.ConnectedAt))
                .Append(" (").Append(e.Result ?? "pending").Append(')')
                .Append(e.UpstreamEndpoint is null ? string.Empty : $" via local {e.UpstreamEndpoint}")
                .Append("; closed ").Append(Format(e.ClosedAt))
                .AppendLine();
        }

        return text.ToString();

        static string Format(DateTime? time) =>
            time is null ? "-" : time.Value.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + "Z";
    }

    private string Relative(DateTime time)
    {
        if (CutAt is not { } cut)
        {
            return string.Empty;
        }

        var seconds = (time - cut).TotalSeconds;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $" [{seconds:+0.000;-0.000} s vs cut]");
    }

    private sealed class AcceptEntry
    {
        public DateTime AcceptedAt { get; init; }

        public string ClientEndpoint { get; set; } = "?";

        public DateTime? ConnectStartedAt { get; set; }

        public DateTime? ConnectedAt { get; set; }

        public string? UpstreamEndpoint { get; set; }

        public string? Result { get; set; }

        public DateTime? ClosedAt { get; set; }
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
