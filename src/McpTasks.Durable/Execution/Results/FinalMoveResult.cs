namespace McpTasks.Durable.Execution.Results;

/// <summary>How the attempts to end a task finished.</summary>
internal enum FinalMoveResult
{
    /// <summary>This instance ended the task.</summary>
    Moved,

    /// <summary>The write matched no row: the task ended elsewhere.</summary>
    EndedElsewhere,

    /// <summary>
    /// Nothing more is written: the instance fenced, or the database stayed unavailable until the
    /// self-fence deadline. The reaper ends the task.
    /// </summary>
    GivenUp,

    /// <summary>Another writer in this process makes the move.</summary>
    NotClaimed,

    /// <summary>
    /// This move is not tried again although the instance has not given up: it failed with an error
    /// that is not retried, or kept failing for <c>SelfFenceAfter</c> while the self-fence deadline
    /// moved on (EXE-033).
    /// </summary>
    Failed,
}
