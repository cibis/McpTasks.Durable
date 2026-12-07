namespace McpTasks.Durable.Storage.Contracts;

/// <summary>Status of a task in <c>active_tasks</c>. There is no transition back to queued.</summary>
/// <remarks>STO-004</remarks>
internal enum ActiveTaskStatus
{
    /// <summary>Waiting to be claimed; no instance owns it.</summary>
    Queued,

    /// <summary>Claimed and running on one instance.</summary>
    Working,

    /// <summary>Held by its instance until an input request is answered.</summary>
    InputRequired,
}
