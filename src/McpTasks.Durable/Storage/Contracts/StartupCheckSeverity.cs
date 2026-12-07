namespace McpTasks.Durable.Storage.Contracts;

/// <summary>What a failed startup check does.</summary>
/// <remarks>STO-033</remarks>
internal enum StartupCheckSeverity
{
    /// <summary>Startup continues; the finding is logged.</summary>
    Warning,

    /// <summary>Startup stops.</summary>
    Error,
}
