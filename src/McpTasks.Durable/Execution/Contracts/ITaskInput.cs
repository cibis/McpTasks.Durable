namespace McpTasks.Durable.Execution.Contracts;

/// <summary>
/// How one running task asks for input. Execution creates one for each call of
/// <see cref="ITaskToolInvoker.InvokeAsync"/> and implements it; the invoker, or the task store acting
/// for that run, calls it. Safe to call from any thread, also while other requests of the task are
/// waiting.
/// </summary>
/// <remarks>EXE-020…027</remarks>
internal interface ITaskInput
{
    /// <summary>
    /// Stores the input request, holds the wait and gives the answer back once every request of the
    /// wait is answered, a running slot is free and the delivery claim succeeded. Until then the task
    /// is a held wait: it is input required and holds no running slot.
    /// </summary>
    /// <param name="requestId">The new request; the client's input request key.</param>
    /// <param name="request">The request exactly as it is to be stored. Execution does not read it.</param>
    /// <param name="cancellationToken">
    /// Stops this caller's waiting only, with an <see cref="OperationCanceledException"/>. The request
    /// is stored even if this is cancelled first; it stays outstanding and the wait is still held. The task's own token needs no passing here: when
    /// it is cancelled the result is null.
    /// </param>
    /// <returns>
    /// The answer exactly as stored. Null when the wait ends without one: the task was cancelled, ended
    /// elsewhere, was fenced, drained or timed out, or its tool has exited. The caller then answers the
    /// tool's request with action <c>cancel</c>, because the tool may not observe its token.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The request was refused because no waiting slot is free; nothing was written.
    /// </exception>
    /// <remarks>
    /// Any other exception means the request could not be stored; no wait is held for it.
    /// <para>EXE-020, EXE-021, EXE-022, EXE-023, EXE-024, EXE-025, EXE-026</para>
    /// </remarks>
    public Task<ReadOnlyMemory<byte>?> RequestAsync(
        Guid requestId,
        ReadOnlyMemory<byte> request,
        CancellationToken cancellationToken);
}
