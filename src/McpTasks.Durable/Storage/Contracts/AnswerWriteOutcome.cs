namespace McpTasks.Durable.Storage.Contracts;

/// <summary>Outcome of the answer write.</summary>
/// <remarks>STO-030</remarks>
internal enum AnswerWriteOutcome
{
    /// <summary>This answer was stored.</summary>
    Written,

    /// <summary>The request already has an answer; the first one wins.</summary>
    AlreadyAnswered,

    /// <summary>No such request on an active task of this owner.</summary>
    TaskNotActive,
}
