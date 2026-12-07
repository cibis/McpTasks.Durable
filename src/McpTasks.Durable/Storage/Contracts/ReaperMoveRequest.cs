namespace McpTasks.Durable.Storage.Contracts;

/// <summary>
/// Input of the two reaper statements that move tasks (sweep and TTL). It carries no status message
/// and no result: a reaper move stores neither.
/// </summary>
/// <param name="BatchSize">
/// Most tasks one call may move. The caller asks for at most 500; a provider need not clamp.
/// </param>
/// <param name="TaskTtl">
/// The configured task TTL; with the retention it sets <c>delete_after</c>. The
/// <c>result_expires_at</c> of a <c>ttl</c> move uses the row's own TTL instead (STO-013).
/// </param>
/// <param name="FinishedRetention">How long finished tasks are kept.</param>
/// <remarks>STO-013, STO-030, STO-034, STO-038</remarks>
internal sealed record ReaperMoveRequest(int BatchSize, TimeSpan TaskTtl, TimeSpan FinishedRetention);
