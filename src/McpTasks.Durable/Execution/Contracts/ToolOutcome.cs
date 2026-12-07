namespace McpTasks.Durable.Execution.Contracts;

/// <summary>How a tool call ended, as the invoker reports it.</summary>
/// <param name="Payload">
/// The bytes exactly as they are to be stored as the task's result: the tool result, or, when
/// <paramref name="Failed"/>, the JSON-RPC error object. The result limit applies to their length: over
/// it, Execution stores a tool error result of its own in place of a tool result, and no result in
/// place of an error object.
/// </param>
/// <param name="Failed">
/// True only when the call ended in a JSON-RPC error: the task fails as a tool error. A tool result
/// with <c>isError</c> is not a failure; its task completes.
/// </param>
/// <remarks>EXE-031, EXE-032</remarks>
internal sealed record ToolOutcome(ReadOnlyMemory<byte> Payload, bool Failed = false);
