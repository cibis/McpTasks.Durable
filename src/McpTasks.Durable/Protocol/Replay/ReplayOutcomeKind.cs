namespace McpTasks.Durable.Protocol.Replay;

/// <summary>Which of the store's outcome methods the SDK called for a run.</summary>
/// <remarks>PRO-052</remarks>
internal enum ReplayOutcomeKind
{
    Completed,
    Failed,
    Cancelled,
}
