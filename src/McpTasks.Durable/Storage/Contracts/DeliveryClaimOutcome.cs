namespace McpTasks.Durable.Storage.Contracts;

/// <summary>Outcome of the delivery claim on an answered input request.</summary>
/// <remarks>STO-030</remarks>
internal enum DeliveryClaimOutcome
{
    /// <summary>This caller changed the row and may deliver the answer.</summary>
    Claimed,

    /// <summary>No row changed; the caller must not deliver.</summary>
    AlreadyDelivered,
}
