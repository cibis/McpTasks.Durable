namespace McpTasks.Durable.Storage.Contracts;

/// <summary>One row of <c>input_requests</c>. It is removed with its active task.</summary>
/// <param name="RequestId">Primary key.</param>
/// <param name="TaskId">The active task that asked.</param>
/// <param name="Request">What the tool asked.</param>
/// <param name="Answer">The first answer; null until answered.</param>
/// <param name="AnsweredAt">When the answer was stored.</param>
/// <param name="DeliveredAt">When the delivery claim succeeded.</param>
/// <remarks>STO-001, STO-002</remarks>
internal sealed record InputRequestRow(
    Guid RequestId,
    Guid TaskId,
    ReadOnlyMemory<byte> Request,
    ReadOnlyMemory<byte>? Answer,
    DateTimeOffset? AnsweredAt,
    DateTimeOffset? DeliveredAt);
