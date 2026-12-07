namespace McpTasks.Conformance;

/// <summary>
/// One <see cref="TcpForwarder"/> per instance name, in front of one database. An instance that was cut
/// off keeps its closed forwarder, and so stays cut off, until <see cref="CloseAll"/>.
/// </summary>
internal sealed class InstanceForwarders
{
    private readonly Dictionary<string, TcpForwarder> _forwarders = new(StringComparer.Ordinal);

    /// <summary>The local port this instance reaches the database through.</summary>
    public int PortFor(string instanceName, string targetHost, int targetPort) =>
        ForwarderFor(instanceName, targetHost, targetPort, ownAddress: false).Port;

    /// <summary>
    /// The forwarder of this instance. With <paramref name="ownAddress"/>, a new forwarder listens on its own
    /// loopback address 127.0.0.n (n = 2, 3, ... the smallest not in use, so they are reused after
    /// <see cref="CloseAll"/>), so that a client's per-host-name DNS cache entries of two instances differ.
    /// </summary>
    public TcpForwarder ForwarderFor(string instanceName, string targetHost, int targetPort, bool ownAddress)
    {
        lock (_forwarders)
        {
            if (!_forwarders.TryGetValue(instanceName, out var forwarder))
            {
                System.Net.IPAddress? address = null;
                if (ownAddress)
                {
                    var used = _forwarders.Values.Select(f => f.Address.GetAddressBytes()[3]).ToHashSet();
                    var n = 2;
                    while (used.Contains((byte)n))
                    {
                        n++;
                    }

                    address = new System.Net.IPAddress([127, 0, 0, (byte)n]);
                }

                forwarder = new TcpForwarder(targetHost, targetPort, address);
                _forwarders.Add(instanceName, forwarder);
            }

            return forwarder;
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

    /// <summary>Tries a TCP connection to the forwarder's address and port and says what happened.</summary>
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
            await client.ConnectAsync(forwarder.Address, forwarder.Port, timeout.Token);
            return $"{forwarder.Address}:{forwarder.Port} CONNECTED (something still listens)";
        }
        catch (System.Net.Sockets.SocketException error)
        {
            return $"{forwarder.Address}:{forwarder.Port} refused/failed ({error.SocketErrorCode})";
        }
        catch (OperationCanceledException)
        {
            return $"{forwarder.Address}:{forwarder.Port} timed out";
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

            static string Time(DateTime? time) =>
                time is null ? "-" : time.Value.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + "Z";

            return string.Join(
                Environment.NewLine,
                _forwarders.Select(pair =>
                {
                    var (accepted, open) = pair.Value.Counts;
                    return $"  forwarder '{pair.Key}': address {pair.Value.Address}, port {pair.Value.Port}, {(pair.Value.IsClosed ? "disposed" : "listening")}, accepted {accepted}, open {open}, "
                        + $"created {Time(pair.Value.CreatedAt)}, cut {Time(pair.Value.CutAt)}"
                        + Environment.NewLine + "    accept log (last 100):" + Environment.NewLine
                        + pair.Value.DescribeLog().TrimEnd();
                }));
        }
    }

    /// <summary>The forwarder ports with their instance names and the upstream port they lead to.</summary>
    public (string Name, int Port, int TargetPort)[] Ports()
    {
        lock (_forwarders)
        {
            return [.. _forwarders.Select(pair => (pair.Key, pair.Value.Port, pair.Value.TargetPort))];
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
