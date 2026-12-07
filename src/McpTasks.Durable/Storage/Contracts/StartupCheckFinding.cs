namespace McpTasks.Durable.Storage.Contracts;

/// <summary>A provider startup check that failed.</summary>
/// <param name="Severity">Whether startup stops or only logs.</param>
/// <param name="Message">What is wrong and how to fix it.</param>
/// <remarks>STO-033</remarks>
internal sealed record StartupCheckFinding(StartupCheckSeverity Severity, string Message);
