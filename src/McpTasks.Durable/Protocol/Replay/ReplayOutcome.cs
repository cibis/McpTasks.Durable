namespace McpTasks.Durable.Protocol.Replay;

/// <summary>How a run ended.</summary>
/// <param name="Kind">The outcome.</param>
/// <param name="Payload">The tool result or error object as UTF-8 JSON; empty when cancelled.</param>
/// <remarks>PRO-052, PRO-056</remarks>
internal sealed record ReplayOutcome(ReplayOutcomeKind Kind, byte[] Payload);
