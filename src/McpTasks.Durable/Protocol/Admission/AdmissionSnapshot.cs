using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Protocol.Admission;

/// <summary>The cached statistics and the wait estimated from them, taken together.</summary>
/// <param name="Statistics">Null before the first refresh.</param>
/// <param name="EstimatedWait">Null while unknown.</param>
/// <remarks>PRO-004</remarks>
internal readonly record struct AdmissionSnapshot(QueueStatistics? Statistics, TimeSpan? EstimatedWait);
