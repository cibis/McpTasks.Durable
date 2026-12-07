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
