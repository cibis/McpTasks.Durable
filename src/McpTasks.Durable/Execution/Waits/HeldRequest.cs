namespace McpTasks.Durable.Execution.Waits;

/// <summary>One stored input request of a held wait.</summary>
/// <remarks>EXE-024, EXE-027</remarks>
internal sealed class HeldRequest(Guid requestId)
{
    private readonly TaskCompletionSource<ReadOnlyMemory<byte>?> _released =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Guid RequestId { get; } = requestId;

    /// <summary>The executor was told that the request is answered.</summary>
    public bool IsAnswered { get; set; }

    /// <summary>This instance won the delivery claim; it is never repeated.</summary>
    public bool IsClaimed { get; set; }

    /// <summary>The answer as read after the claim; null until then.</summary>
    public ReadOnlyMemory<byte>? Answer { get; set; }

    /// <summary>Completes only when the answer is released; a wait that ends otherwise never does.</summary>
    public Task<ReadOnlyMemory<byte>?> Released => _released.Task;

    public void Release() => _released.TrySetResult(Answer);
}
