namespace McpTasks.Durable.Storage.Contracts;

/// <summary>Outcome of the move.</summary>
/// <remarks>STO-011</remarks>
internal enum MoveOutcome
{
    /// <summary>This call ended the task.</summary>
    Moved,

    /// <summary>
    /// No row matched and nothing was written: another writer ended the task first, or, for the
    /// owner variant, the caller no longer owns it.
    /// </summary>
    AlreadyEnded,
}
