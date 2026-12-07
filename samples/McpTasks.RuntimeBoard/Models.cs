namespace McpTasks.RuntimeBoard;

// What /api/snapshot and /api/events serve. Property names are camelCase on the wire.

internal sealed record InstanceRow(
    string Id,
    string Name,
    string State,
    string? DeadReason,
    double LeaseInSeconds,
    int Claims15m,
    IReadOnlyDictionary<string, string> Labels,
    bool Leader,
    double? DeadForSeconds);

internal sealed record TaskRow(
    string TaskId,
    string OwnerIssuer,
    string OwnerSubject,
    string Status,
    string? InstanceId,
    string Tool,
    string? StatusMessage,
    long QueuedAgeMs,
    long? ClaimedAgeMs,
    long QueueWaitMs,
    double ExpiresInSeconds,
    int OpenInputs);

internal sealed record FinishedRow(
    string TaskId,
    string OwnerIssuer,
    string OwnerSubject,
    string? InstanceId,
    string Tool,
    string Status,
    string? TerminalReason,
    string Outcome,
    string? StatusMessage,
    long QueuedMs,
    long? RunMs,
    long EndedAgoMs);

internal sealed record QueueInfo(int Depth, long? OldestAgeMs);

internal sealed record MinuteBucket(int MinutesAgo, string Outcome, int Count);

internal sealed record WindowStats(int Count, double? AvgQueuedMs, long? MaxQueuedMs, double? AvgRunMs, long? MaxRunMs);

internal sealed record BoardEvent(long Id, DateTimeOffset At, string Kind, string Text, string? TaskId, string? InstanceId, string? Outcome);

internal sealed record Snapshot(
    long Seq,
    DateTimeOffset TakenAt,
    string Provider,
    string? Error,
    string? LeaderId,
    QueueInfo Queue,
    IReadOnlyList<InstanceRow> Instances,
    IReadOnlyList<TaskRow> Tasks,
    IReadOnlyList<FinishedRow> Finished,
    IReadOnlyList<MinuteBucket> PerMinute,
    WindowStats Stats,
    IReadOnlyList<BoardEvent>? Events);
