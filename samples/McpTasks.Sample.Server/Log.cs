using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Sample.Server;

/// <summary>
/// The sample's log messages. The system tests match <c>tool_started</c>, <c>tool_tick</c>,
/// <c>tool_ended</c> and <c>task_ended</c>: keep them stable (see README.md).
/// </summary>
internal static partial class Log
{
    [LoggerMessage(1, LogLevel.Information, "tool_started tool={Tool} marker={Marker} instance={Instance}")]
    public static partial void ToolStarted(this ILogger logger, string tool, string marker, string instance);

    [LoggerMessage(2, LogLevel.Information, "tool_tick tool={Tool} marker={Marker} instance={Instance} second={Second}")]
    public static partial void ToolTick(this ILogger logger, string tool, string marker, string instance, int second);

    [LoggerMessage(3, LogLevel.Information, "tool_ended tool={Tool} marker={Marker} instance={Instance} outcome={Outcome}")]
    public static partial void ToolEnded(this ILogger logger, string tool, string marker, string instance, string outcome);

    [LoggerMessage(4, LogLevel.Information,
        "task_ended taskId={TaskId} tool={Tool} status={Status} reason={Reason} instance={Instance} instanceId={InstanceId}")]
    public static partial void TaskEnded(
        this ILogger logger,
        string taskId,
        string tool,
        TaskTerminalStatus status,
        TaskTerminalReason reason,
        string instance,
        Guid instanceId);

    [LoggerMessage(5, LogLevel.Warning,
        "No authentication is configured and Sample:TrustOwnerHeader is false: every task call will be refused.")]
    public static partial void NoAuthentication(this ILogger logger);

    [LoggerMessage(6, LogLevel.Information, "The Data Protection key ring is ready.")]
    public static partial void KeyRingReady(this ILogger logger);

    [LoggerMessage(7, LogLevel.Error, "Preparing the Data Protection key ring failed.")]
    public static partial void KeyRingFailed(this ILogger logger, Exception exception);

    [LoggerMessage(8, LogLevel.Information, "Waiting for the database for up to {Seconds} s (Sample:DatabaseWaitSeconds).")]
    public static partial void DatabaseWaitStarted(this ILogger logger, int seconds);

    [LoggerMessage(9, LogLevel.Warning,
        "The database did not answer: attempt {Attempt}, {Elapsed:F1} s elapsed, error {ErrorType}.")]
    public static partial void DatabaseWaitAttemptFailed(this ILogger logger, int attempt, double elapsed, string errorType);

    [LoggerMessage(10, LogLevel.Information, "The database answered after {Elapsed:F1} s.")]
    public static partial void DatabaseWaitReady(this ILogger logger, double elapsed);

    [LoggerMessage(11, LogLevel.Information, "The busy marker is on: queue {Queue} in storage account {Account}.")]
    public static partial void BusyMarkerStarted(this ILogger logger, string account, string queue);

    [LoggerMessage(12, LogLevel.Warning, "Sending the busy marker failed: error {ErrorType}.")]
    public static partial void BusyMarkerSendFailed(this ILogger logger, string errorType);

    [LoggerMessage(13, LogLevel.Debug, "Busy marker sent.")]
    public static partial void BusyMarkerSent(this ILogger logger);

    [LoggerMessage(14, LogLevel.Warning, "Clearing the busy marker queue failed: error {ErrorType}.")]
    public static partial void BusyMarkerClearFailed(this ILogger logger, string errorType);

    [LoggerMessage(15, LogLevel.Debug, "Busy marker queue cleared.")]
    public static partial void BusyMarkerCleared(this ILogger logger);
}
