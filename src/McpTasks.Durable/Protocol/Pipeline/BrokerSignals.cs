using ModelContextProtocol;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// The fixed limits of the sends Protocol makes in broker mode, and the retryable error of a signal
/// that was not sent.
/// </summary>
/// <remarks>PRO-072, PRO-075</remarks>
internal static class BrokerSignals
{
    /// <summary>
    /// The longest a send may take: its token is cancelled after this time. Fixed, not an option.
    /// </summary>
    /// <remarks>PRO-075</remarks>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>The <c>retryAfterSeconds</c> of <see cref="NotSent"/>.</summary>
    /// <remarks>PRO-075</remarks>
    public const int RetryAfterSeconds = 5;

    /// <summary>
    /// The retryable error of a <c>tasks/cancel</c> or <c>tasks/update</c> whose signal to the task's
    /// instance was not sent. It carries no detail of the failure.
    /// </summary>
    /// <remarks>PRO-075</remarks>
    public static McpProtocolException NotSent()
    {
        var exception = new McpProtocolException(
            "The instance running the task could not be told. Retry the request.",
            McpErrorCode.InternalError);
        exception.Data["reason"] = "signal_failed";
        exception.Data["retryAfterSeconds"] = RetryAfterSeconds;
        return exception;
    }
}
