namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>Who a task belongs to. Only the same owner can see or change the task.</summary>
/// <param name="Issuer">Owner scope: issuer.</param>
/// <param name="Subject">Owner scope: subject.</param>
/// <remarks>HST-030</remarks>
public sealed record McpTaskOwner(string Issuer, string Subject);
