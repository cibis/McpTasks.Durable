using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.AzureServiceBus;

/// <summary>Log events of the Service Bus broker.</summary>
internal static partial class Log
{
    [LoggerMessage(EventId = 1, EventName = "mcptasks.broker.signal_handler_failed", Level = LogLevel.Warning,
        Message = "A signal handler failed for task {TaskId}; the signal is abandoned and delivered again.")]
    internal static partial void SignalHandlerFailed(ILogger logger, Guid taskId, Exception exception);

    [LoggerMessage(EventId = 2, EventName = "mcptasks.broker.malformed_message", Level = LogLevel.Warning,
        Message = "A message on {EntityPath} (id {MessageId}) is not a broker message; it is dropped.")]
    internal static partial void MalformedMessage(ILogger logger, string entityPath, string messageId);

    [LoggerMessage(EventId = 3, EventName = "mcptasks.broker.receive_error", Level = LogLevel.Warning,
        Message = "Receiving signals from {EntityPath} failed ({ErrorSource}); the processor tries again.")]
    internal static partial void ReceiveError(ILogger logger, string entityPath, string errorSource, Exception exception);

    [LoggerMessage(EventId = 4, EventName = "mcptasks.broker.leader_session_acquired", Level = LogLevel.Information,
        Message = "This instance now receives the leader channel (session '{SessionId}' of {EntityPath}).")]
    internal static partial void LeaderSessionAcquired(ILogger logger, string sessionId, string entityPath);

    [LoggerMessage(EventId = 6, EventName = "mcptasks.broker.wakeup_trailing_send_failed", Level = LogLevel.Warning,
        Message = "A trailing wake-up for tool {ToolName} could not be sent; the next announcement sends at once.")]
    internal static partial void TrailingWakeUpFailed(ILogger logger, string toolName, Exception exception);

    [LoggerMessage(EventId = 5, EventName = "mcptasks.broker.leader_session_released", Level = LogLevel.Information,
        Message = "This instance no longer receives the leader channel (session '{SessionId}' of {EntityPath}).")]
    internal static partial void LeaderSessionReleased(ILogger logger, string sessionId, string entityPath);
}
