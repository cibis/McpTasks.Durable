using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// Input of the move, the one statement that ends a task. A reason is given if and only if the
/// status is <see cref="TaskTerminalStatus.Failed"/>.
/// </summary>
/// <remarks>STO-004, STO-030</remarks>
internal sealed record MoveRequest
{
    /// <summary>Creates a move request.</summary>
    /// <exception cref="ArgumentException">The status and reason do not match.</exception>
    /// <remarks>STO-004</remarks>
    public MoveRequest(
        Guid taskId,
        TaskTerminalStatus status,
        TaskTerminalReason reason,
        string? statusMessage,
        ReadOnlyMemory<byte>? result,
        Guid? ownerInstanceId,
        TimeSpan taskTtl,
        TimeSpan finishedRetention)
    {
        if ((status == TaskTerminalStatus.Failed) == (reason == TaskTerminalReason.None))
        {
            throw new ArgumentException(
                $"Terminal reason {reason} is not valid for status {status}.", nameof(reason));
        }

        TaskId = taskId;
        Status = status;
        Reason = reason;
        StatusMessage = statusMessage;
        Result = result;
        OwnerInstanceId = ownerInstanceId;
        TaskTtl = taskTtl;
        FinishedRetention = finishedRetention;
    }

    /// <summary>The task to end.</summary>
    public Guid TaskId { get; }

    /// <summary>The terminal status.</summary>
    public TaskTerminalStatus Status { get; }

    /// <summary>Why the task failed; otherwise <see cref="TaskTerminalReason.None"/>.</summary>
    public TaskTerminalReason Reason { get; }

    /// <summary>The final status message.</summary>
    public string? StatusMessage { get; }

    /// <summary>The result payload, if any.</summary>
    public ReadOnlyMemory<byte>? Result { get; }

    /// <summary>
    /// Set for the owner variant, which moves the task only while this instance owns it. Null for
    /// writers that do not own the task (cancel, reaper, TTL).
    /// </summary>
    /// <remarks>STO-012</remarks>
    public Guid? OwnerInstanceId { get; }

    /// <summary>The task TTL; with the retention it sets <c>delete_after</c>.</summary>
    /// <remarks>STO-013</remarks>
    public TimeSpan TaskTtl { get; }

    /// <summary>How long finished tasks are kept.</summary>
    /// <remarks>STO-013</remarks>
    public TimeSpan FinishedRetention { get; }
}
