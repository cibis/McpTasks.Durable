using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>The log events of Protocol. No arguments, answers, owners or request payloads.</summary>
internal static partial class ProtocolLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "A tools/call could not be accepted.")]
    public static partial void CallFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "An input request of task {TaskId} got no answer; the tool is answered with cancel.")]
    public static partial void InputRequestFailed(this ILogger logger, string taskId, Exception exception);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "The terminal callback of cancelled task {TaskId} did not run to its end.")]
    public static partial void TerminalCallbackFailed(this ILogger logger, Guid taskId, Exception exception);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Debug,
        Message = "A connection opened after its call was shed could not be closed.")]
    public static partial void AbandonedConnectionFailed(this ILogger logger, Exception exception);

    /// <summary>
    /// Expected under load, so Debug, and only the type of <paramref name="failure"/>; null when the
    /// read found nothing.
    /// </summary>
    /// <remarks>PRO-019</remarks>
    public static void StoredTaskNotRead(this ILogger logger, Guid taskId, Exception? failure)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.StoredTaskNotReadBecause(taskId, failure?.GetType().Name ?? "not found");
        }
    }

    [LoggerMessage(
        EventId = 5,
        EventName = "StoredTaskNotRead",
        Level = LogLevel.Debug,
        Message = "Task {TaskId} is stored but was not read back ({Cause}); the reply reports this instance's time and the configured TTL.")]
    private static partial void StoredTaskNotReadBecause(this ILogger logger, Guid taskId, string cause);

    [LoggerMessage(
        EventId = 6,
        Level = LogLevel.Warning,
        Message = "Task {TaskId} is stored, but releasing its database connection failed.")]
    public static partial void StoredCallConnectionFailed(this ILogger logger, Guid taskId, Exception exception);

    /// <remarks>PRO-019</remarks>
    public static void AbandonedReadFailed(this ILogger logger, Exception failure)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.AbandonedReadEndedWith(failure.GetType().Name);
        }
    }

    [LoggerMessage(
        EventId = 7,
        EventName = "AbandonedReadFailed",
        Level = LogLevel.Debug,
        Message = "An abandoned read of a stored task ended with {Cause}.")]
    private static partial void AbandonedReadEndedWith(this ILogger logger, string cause);
}
