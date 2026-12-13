namespace McpTasks.Durable.AzureServiceBus;

/// <summary>
/// The Service Bus entities the broker uses. Infrastructure (Bicep) creates them; the broker never
/// creates an entity.
/// </summary>
/// <remarks>SBR-001, SBR-008</remarks>
public sealed class AzureServiceBusBrokerOptions
{
    /// <summary>The queue for work wake-ups. Not session-enabled. Default <c>work</c>.</summary>
    /// <remarks>SBR-002, SBR-008</remarks>
    public string WorkQueueName { get; set; } = "work";

    /// <summary>The session-enabled queue for signals to one instance. Default <c>signals</c>.</summary>
    /// <remarks>SBR-004, SBR-008</remarks>
    public string SignalQueueName { get; set; } = "signals";
}
