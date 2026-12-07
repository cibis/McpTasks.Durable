namespace McpTasks.Durable.ControlPlane.Contracts;

/// <summary>
/// The tools this instance can run, so that it claims no task of another tool. Implemented outside
/// ControlPlane.
/// </summary>
/// <remarks>CTL-024</remarks>
internal interface ITaskToolCatalog
{
    /// <summary>
    /// The tool names, as stored with a task. Read before each claim on the instance loop's thread,
    /// so it must return a value already in memory, without blocking or I/O. While empty the instance
    /// claims nothing. A returned collection must not change afterwards.
    /// </summary>
    /// <remarks>CTL-024</remarks>
    public IReadOnlyCollection<string> ToolNames { get; }
}
