namespace McpTasks.Sample.Server;

/// <summary>The busy rule of the scale-to-zero profile.</summary>
/// <remarks>REF-048</remarks>
internal static class BusyMarker
{
    /// <summary>
    /// True when tasks run, tasks wait for input or the queue holds tasks. A value below 0 counts as 0.
    /// </summary>
    /// <remarks>REF-048</remarks>
    public static bool IsBusy(long running, long waiting, long queueDepth) =>
        running > 0 || waiting > 0 || queueDepth > 0;
}
