using System.Globalization;
using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.AzureServiceBus;

/// <summary>
/// The message format: ids and tool names in properties, an empty body, never a payload.
/// </summary>
/// <remarks>SBR-006</remarks>
internal static class SignalMessages
{
    internal const string KindProperty = "mcptasks.kind";
    internal const string TaskIdProperty = "mcptasks.taskId";
    internal const string RequestIdProperty = "mcptasks.requestId";
    internal const string ToolNameProperty = "mcptasks.toolName";
    internal const string ExpiresAtProperty = "mcptasks.expiresAt";

    /// <summary>The application property of a leader message that lists its signals.</summary>
    /// <remarks>SBR-017</remarks>
    internal const string SignalsProperty = "mcptasks.signals";

    /// <summary>The most characters of entries in one leader message (the property limit is far above).</summary>
    /// <remarks>SBR-017</remarks>
    internal const int MaxMessageChars = 32_000;

    /// <summary>The fixed session of the leader channel on the signal queue; never an instance id (format <c>D</c>).</summary>
    /// <remarks>SBR-010</remarks>
    internal const string LeaderSessionId = "leader";

    /// <summary>A work wake-up: the tool name is the subject.</summary>
    /// <remarks>SBR-002, SBR-006</remarks>
    internal static ServiceBusMessage ToMessage(McpTaskWork work, TimeSpan timeToLive) =>
        new() { Subject = work.ToolName, TimeToLive = timeToLive };

    /// <summary>Reads a wake-up; null when the message carries no tool name.</summary>
    /// <remarks>SBR-003, SBR-006</remarks>
    internal static McpTaskWork? ToWork(ServiceBusReceivedMessage message) =>
        string.IsNullOrEmpty(message.Subject) ? null : new McpTaskWork(message.Subject);

    /// <summary>A signal for one instance: the session id is the instance id.</summary>
    /// <remarks>SBR-004, SBR-006</remarks>
    internal static ServiceBusMessage ToMessage(Guid instanceId, McpTaskSignal signal, TimeSpan timeToLive) =>
        ToMessage(SessionId(instanceId), signal, timeToLive);

    /// <summary>A signal on the session <paramref name="sessionId"/> (an instance's, or the leader's).</summary>
    /// <remarks>SBR-004, SBR-006, SBR-010</remarks>
    internal static ServiceBusMessage ToMessage(string sessionId, McpTaskSignal signal, TimeSpan timeToLive)
    {
        var message = new ServiceBusMessage
        {
            SessionId = sessionId,
            Subject = signal.Kind.ToString(),
            TimeToLive = timeToLive,
        };
        message.ApplicationProperties[KindProperty] = signal.Kind.ToString();
        message.ApplicationProperties[TaskIdProperty] = signal.TaskId.ToString("D");
        if (signal.RequestId is { } requestId)
        {
            message.ApplicationProperties[RequestIdProperty] = requestId.ToString("D");
        }

        if (!string.IsNullOrEmpty(signal.ToolName))
        {
            message.ApplicationProperties[ToolNameProperty] = signal.ToolName;
        }

        if (signal.ExpiresAt is { } expiresAt)
        {
            message.ApplicationProperties[ExpiresAtProperty] = expiresAt.ToString("O", CultureInfo.InvariantCulture);
        }

        return message;
    }

    /// <summary>Reads a signal; null when the message is not one this broker wrote.</summary>
    /// <remarks>SBR-005, SBR-006</remarks>
    internal static McpTaskSignal? ToSignal(ServiceBusReceivedMessage message)
    {
        var properties = message.ApplicationProperties;
        if (!properties.TryGetValue(KindProperty, out var kindValue)
            || kindValue is not string kindText
            || !Enum.TryParse<McpTaskSignalKind>(kindText, ignoreCase: false, out var kind)
            || !Enum.IsDefined(kind)
            || !properties.TryGetValue(TaskIdProperty, out var taskValue)
            || taskValue is not string taskText
            || !Guid.TryParseExact(taskText, "D", out var taskId))
        {
            return null;
        }

        Guid? requestId = null;
        if (properties.TryGetValue(RequestIdProperty, out var requestValue))
        {
            if (requestValue is not string requestText || !Guid.TryParseExact(requestText, "D", out var parsed))
            {
                return null;
            }

            requestId = parsed;
        }

        string? toolName = null;
        if (properties.TryGetValue(ToolNameProperty, out var toolValue))
        {
            if (toolValue is not string toolText || toolText.Length == 0)
            {
                return null;
            }

            toolName = toolText;
        }

        DateTimeOffset? expiresAt = null;
        if (properties.TryGetValue(ExpiresAtProperty, out var expiresValue))
        {
            if (expiresValue is not string expiresText
                || !DateTimeOffset.TryParseExact(
                    expiresText, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                return null;
            }

            expiresAt = parsed;
        }

        return new McpTaskSignal(kind, taskId, requestId, toolName, expiresAt);
    }

    /// <summary>
    /// The leader messages for a list of signals: one message per at most <see cref="MaxMessageChars"/>
    /// characters of entries (one message for 100 signals of normal size). Each message has the session
    /// <c>leader</c>, the subject <c>Signals</c> and the application property <see cref="SignalsProperty"/>:
    /// entries joined by a line feed, each entry <c>kind|taskId|requestId|toolName|expiresAt</c> (an absent
    /// field is empty; the tool name is percent-encoded; ids in format <c>D</c>, time in format <c>O</c>).
    /// </summary>
    /// <remarks>SBR-006, SBR-010, SBR-017</remarks>
    internal static IReadOnlyList<ServiceBusMessage> ToLeaderMessages(
        IReadOnlyList<McpTaskSignal> signals,
        TimeSpan timeToLive)
    {
        var messages = new List<ServiceBusMessage>();
        var text = new System.Text.StringBuilder();
        foreach (var signal in signals)
        {
            var entry = ToEntry(signal);
            if (text.Length > 0 && text.Length + entry.Length + 1 > MaxMessageChars)
            {
                messages.Add(ToLeaderMessage(text.ToString(), timeToLive));
                text.Clear();
            }

            if (text.Length > 0)
            {
                text.Append('\n');
            }

            text.Append(entry);
        }

        if (text.Length > 0)
        {
            messages.Add(ToLeaderMessage(text.ToString(), timeToLive));
        }

        return messages;
    }

    /// <summary>
    /// Reads the signals of a message: the entries of a leader message (<see cref="SignalsProperty"/>) or
    /// the one signal of a single-signal message of the previous format; null when it is neither, or any
    /// entry does not parse.
    /// </summary>
    /// <remarks>SBR-005, SBR-006, SBR-017</remarks>
    internal static IReadOnlyList<McpTaskSignal>? ToSignals(ServiceBusReceivedMessage message)
    {
        if (!message.ApplicationProperties.TryGetValue(SignalsProperty, out var value))
        {
            return ToSignal(message) is { } single ? [single] : null;
        }

        if (value is not string text || text.Length == 0)
        {
            return null;
        }

        var signals = new List<McpTaskSignal>();
        foreach (var entry in text.Split('\n'))
        {
            var fields = entry.Split('|');
            if (fields.Length != 5
                || !Enum.TryParse<McpTaskSignalKind>(fields[0], ignoreCase: false, out var kind)
                || !Enum.IsDefined(kind)
                || !Guid.TryParseExact(fields[1], "D", out var taskId))
            {
                return null;
            }

            Guid? requestId = null;
            if (fields[2].Length > 0)
            {
                if (!Guid.TryParseExact(fields[2], "D", out var parsed))
                {
                    return null;
                }

                requestId = parsed;
            }

            DateTimeOffset? expiresAt = null;
            if (fields[4].Length > 0)
            {
                if (!DateTimeOffset.TryParseExact(
                        fields[4], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                {
                    return null;
                }

                expiresAt = parsed;
            }

            var toolName = fields[3].Length > 0 ? Uri.UnescapeDataString(fields[3]) : null;
            signals.Add(new McpTaskSignal(kind, taskId, requestId, toolName, expiresAt));
        }

        return signals;
    }

    private static string ToEntry(McpTaskSignal signal) =>
        string.Join(
            '|',
            signal.Kind.ToString(),
            signal.TaskId.ToString("D", CultureInfo.InvariantCulture),
            signal.RequestId?.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty,
            string.IsNullOrEmpty(signal.ToolName) ? string.Empty : Uri.EscapeDataString(signal.ToolName),
            signal.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty);

    private static ServiceBusMessage ToLeaderMessage(string entries, TimeSpan timeToLive)
    {
        var message = new ServiceBusMessage
        {
            SessionId = LeaderSessionId,
            Subject = "Signals",
            TimeToLive = timeToLive,
        };
        message.ApplicationProperties[SignalsProperty] = entries;
        return message;
    }

    /// <summary>The session id of an instance.</summary>
    /// <remarks>SBR-004</remarks>
    internal static string SessionId(Guid instanceId) => instanceId.ToString("D", CultureInfo.InvariantCulture);
}
