namespace McpTasks.Durable.Storage.Contracts;

/// <summary>An input request of an active task that has no answer yet.</summary>
/// <param name="RequestId">The request id, which is the key the client answers with.</param>
/// <param name="Request">What the tool asked, as stored.</param>
/// <remarks>STO-024</remarks>
internal sealed record OutstandingInputRequest(Guid RequestId, ReadOnlyMemory<byte> Request);
