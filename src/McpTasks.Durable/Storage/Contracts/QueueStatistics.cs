namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The fleet-wide numbers admission decides from.</summary>
/// <param name="Depth">Number of queued tasks.</param>
/// <param name="OldestQueuedAge">
/// Age of the oldest queued task, computed on the database clock and never negative; null when the
/// queue is empty.
/// </param>
/// <param name="Claims15mSum">
/// Sum of <c>claims_15m</c> over the instances whose state is active, expired leases included; 0
/// when there is none. The numerator of the drain rate.
/// </param>
/// <param name="ClaimsInWindow">
/// Claims made in the 15-minute window, which admission compares with its minimum. Always equal to
/// <paramref name="Claims15mSum"/>: the instances' reports are the only record of claims.
/// </param>
/// <param name="ReadAt">When the numbers were read, on the database clock.</param>
/// <remarks>STO-030, STO-039</remarks>
internal sealed record QueueStatistics(
    long Depth,
    TimeSpan? OldestQueuedAge,
    long Claims15mSum,
    long ClaimsInWindow,
    DateTimeOffset ReadAt);
