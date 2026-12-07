namespace McpTasks.Durable.Telemetry.Contracts;

/// <summary>Why a call was refused.</summary>
/// <remarks>TEL-003</remarks>
internal enum CallRejectionReason
{
    /// <summary><c>owner_queue_full</c></summary>
    OwnerQueueFull,

    /// <summary><c>queue_wait</c></summary>
    QueueWait,

    /// <summary><c>queue_full</c></summary>
    QueueFull,

    /// <summary><c>rate_limited</c></summary>
    RateLimited,

    /// <summary><c>shed</c></summary>
    Shed,

    /// <summary><c>fenced</c></summary>
    Fenced,
}
