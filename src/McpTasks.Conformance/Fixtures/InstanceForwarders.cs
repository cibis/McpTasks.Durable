namespace McpTasks.Conformance;

/// <summary>
/// One <see cref="TcpForwarder"/> per instance name, in front of one database. An instance that was cut
/// off keeps its closed forwarder, and so stays cut off, until <see cref="CloseAll"/>.
/// </summary>
internal sealed class InstanceForwarders
{
    private readonly Dictionary<string, TcpForwarder> _forwarders = new(StringComparer.Ordinal);

    /// <summary>The local port this instance reaches the database through.</summary>
    public int PortFor(string instanceName, string targetHost, int targetPort)
    {
        lock (_forwarders)
        {
            if (!_forwarders.TryGetValue(instanceName, out var forwarder))
            {
                forwarder = new TcpForwarder(targetHost, targetPort);
                _forwarders.Add(instanceName, forwarder);
            }

            return forwarder.Port;
        }
    }

    public void CutOff(string instanceName)
    {
        TcpForwarder? forwarder;
        lock (_forwarders)
        {
            if (!_forwarders.TryGetValue(instanceName, out forwarder))
            {
                throw new InvalidOperationException($"No instance '{instanceName}' has been configured since the last reset.");
            }
        }

        // The closed forwarder stays registered.
        forwarder.Dispose();
    }

    /// <summary>Tries a TCP connection to the forwarder's port on 127.0.0.1 and says what happened.</summary>
    public async Task<string> ProbeAsync(string instanceName)
    {
        TcpForwarder? forwarder;
        lock (_forwarders)
        {
            _forwarders.TryGetValue(instanceName, out forwarder);
        }

        if (forwarder is null)
        {
            return "no forwarder registered";
        }

        using var client = new System.Net.Sockets.TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, forwarder.Port, timeout.Token);
            return $"127.0.0.1:{forwarder.Port} CONNECTED (something still listens)";
        }
        catch (System.Net.Sockets.SocketException error)
        {
            return $"127.0.0.1:{forwarder.Port} refused/failed ({error.SocketErrorCode})";
        }
        catch (OperationCanceledException)
        {
            return $"127.0.0.1:{forwarder.Port} timed out";
        }
    }

    public string[] Names()
    {
        lock (_forwarders)
        {
            return [.. _forwarders.Keys];
        }
    }

    /// <summary>The state of every forwarder, one line each.</summary>
    public string Describe()
    {
        lock (_forwarders)
        {
            if (_forwarders.Count == 0)
            {
                return "(no forwarders)";
            }

            return string.Join(
                Environment.NewLine,
                _forwarders.Select(pair =>
                {
                    var (accepted, open) = pair.Value.Counts;
                    return $"  forwarder '{pair.Key}': port {pair.Value.Port}, {(pair.Value.IsClosed ? "disposed" : "listening")}, accepted {accepted}, open {open}";
                }));
        }
    }

    public void CloseAll()
    {
        lock (_forwarders)
        {
            foreach (var forwarder in _forwarders.Values)
            {
                forwarder.Dispose();
            }

            _forwarders.Clear();
        }
    }
}
