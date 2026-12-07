namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// The logical service names the scenarios use (<c>app1</c>, <c>app2</c>, the <c>app-extra</c> replicas) for the
/// replicas of one Container App, in the order the replicas appear. A replica keeps its name for as long as it runs.
/// </summary>
public sealed class ReplicaMap
{
    private readonly Dictionary<string, string> _logicalOf = [];

    /// <summary>The n-th logical name: <c>app1</c>, <c>app2</c>, then <c>app-extra-1</c>, <c>app-extra-2</c>, ...</summary>
    public static string LogicalName(int index) => index switch
    {
        0 => "app1",
        1 => "app2",
        _ => $"app-extra-{index - 1}",
    };

    /// <summary>Gives each new replica the first logical name no running replica has; forgets replicas that are gone.</summary>
    public IReadOnlyDictionary<string, string> Update(IEnumerable<string> runningReplicas)
    {
        var running = runningReplicas.Order(StringComparer.Ordinal).ToList();
        foreach (var gone in _logicalOf.Keys.Except(running).ToList())
        {
            _logicalOf.Remove(gone);
        }

        foreach (var replica in running.Where(r => !_logicalOf.ContainsKey(r)))
        {
            var index = 0;
            while (_logicalOf.ContainsValue(LogicalName(index)))
            {
                index++;
            }

            _logicalOf[replica] = LogicalName(index);
        }

        return new Dictionary<string, string>(_logicalOf);
    }

    /// <summary>The replica of a logical name, or <see langword="null"/>.</summary>
    public string? ReplicaOf(string logical) => _logicalOf.FirstOrDefault(p => p.Value == logical).Key;
}
