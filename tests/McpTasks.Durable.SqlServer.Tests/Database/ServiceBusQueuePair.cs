namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// The two Service Bus queues of one deployment in broker mode: the work queue and the session-enabled
/// signal queue, whose <c>leader</c> session the deployment's leader holds (SBR-008, SBR-011).
/// </summary>
public sealed record ServiceBusQueuePair(string WorkQueueName, string SignalQueueName);
