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

    /// <remarks>PRO-072</remarks>
    [LoggerMessage(
        EventId = 8,
        Level = LogLevel.Warning,
        Message = "Queued task {TaskId} could not be announced through the broker; the leader announces queued work again.")]
    public static partial void WorkNotAnnounced(this ILogger logger, Guid taskId, Exception exception);

    /// <remarks>PRO-076</remarks>
    [LoggerMessage(
        EventId = 10,
        Level = LogLevel.Warning,
        Message = "Queued task {TaskId} could not be reported to the leader through the broker; the leader's safety scan finds it.")]
    public static partial void LeaderNotTold(this ILogger logger, Guid taskId, Exception exception);

    /// <remarks>PRO-083</remarks>
    [LoggerMessage(
        EventId = 11,
        Level = LogLevel.Warning,
        Message = "A request was refused: the owner's issuer or subject is longer than 400 characters.")]
    public static partial void OwnerTooLong(this ILogger logger);

    /// <remarks>PRO-078</remarks>
    [LoggerMessage(
        EventId = 12,
        Level = LogLevel.Warning,
        Message = "A {Method} request was refused: the owner is above the write rate limit.")]
    public static partial void WriteRateLimited(this ILogger logger, string method);

    /// <remarks>PRO-080</remarks>
    [LoggerMessage(
        EventId = 13,
        Level = LogLevel.Warning,
        Message = "A tools/call was refused: its arguments are larger than MaxArgumentsBytes.")]
    public static partial void ArgumentsTooLarge(this ILogger logger);

    /// <remarks>PRO-081</remarks>
    [LoggerMessage(
        EventId = 14,
        Level = LogLevel.Warning,
        Message = "A tasks/update was refused: an answer is larger than MaxAnswerBytes.")]
    public static partial void AnswerTooLarge(this ILogger logger);

    /// <remarks>PRO-079</remarks>
    [LoggerMessage(
        EventId = 16,
        Level = LogLevel.Warning,
        Message = "A tasks/update was refused: it carries more answer keys than allowed.")]
    public static partial void TooManyAnswerKeys(this ILogger logger);

    /// <remarks>PRO-082</remarks>
    [LoggerMessage(
        EventId = 15,
        Level = LogLevel.Warning,
        Message = "A request was refused with status 413: its body is larger than the {Limit} bytes the server reads.")]
    public static partial void BodyTooLarge(this ILogger logger, long limit);

    /// <remarks>PRO-075</remarks>
    [LoggerMessage(
        EventId = 9,
        Level = LogLevel.Warning,
        Message = "The {Kind} signal of task {TaskId} could not be sent to instance {InstanceId}; the client is asked to retry.")]
    public static partial void SignalNotSent(
        this ILogger logger,
        string kind,
        Guid taskId,
        Guid instanceId,
        Exception exception);
}
