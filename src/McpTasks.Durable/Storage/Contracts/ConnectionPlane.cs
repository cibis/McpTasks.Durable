namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// The four connection planes. <see cref="Data"/> is the data plane; the other three are separate
/// control connections, so a busy main pool cannot delay them.
/// </summary>
/// <remarks>STO-032</remarks>
internal enum ConnectionPlane
{
    /// <summary>The main pool. Statement timeout 5 s.</summary>
    Data,

    /// <summary>A dedicated, non-pooled control connection. Statement timeout 2 s.</summary>
    Heartbeat,

    /// <summary>The instance loop's control connection. Statement timeout 2 s.</summary>
    InstanceLoop,

    /// <summary>The leader's control connection. Statement timeout 2 s.</summary>
    Leader,
}
