using McpTasks.Durable.Telemetry.Contracts;
using ModelContextProtocol;

namespace McpTasks.Durable.Protocol.Admission;

/// <summary>
/// Builds the retryable error of a refusal, <c>-32603</c> for each reason, and counts it, once for
/// each.
/// </summary>
/// <remarks>PRO-006, PRO-011</remarks>
internal sealed class Refusals(IMcpTasksMetrics metrics, AdmissionEstimate estimate)
{
    /// <summary>A refused <c>tools/call</c>.</summary>
    /// <remarks>PRO-006</remarks>
    public McpProtocolException Call(CallRejectionReason reason, TimeSpan? estimatedWait) =>
        Create(
            reason,
            AdmissionEstimate.RetryAfterSeconds(estimatedWait),
            "The server cannot accept the call now. Retry later.");

    /// <summary>A refused <c>tools/call</c>, with the retry hint from the latest statistics.</summary>
    /// <remarks>PRO-006</remarks>
    public McpProtocolException Call(CallRejectionReason reason) => Call(reason, estimate.Read().EstimatedWait);

    /// <summary>A <c>tasks/get</c> above the owner's rate.</summary>
    /// <remarks>PRO-011</remarks>
    public McpProtocolException RateLimited(int retryAfterSeconds) =>
        Create(
            CallRejectionReason.RateLimited,
            retryAfterSeconds,
            "Too many tasks/get requests. Retry later.");

    /// <summary>A <c>tasks/update</c> or <c>tasks/cancel</c> above the owner's rate.</summary>
    /// <remarks>PRO-078</remarks>
    public McpProtocolException WriteRateLimited(int retryAfterSeconds) =>
        Create(
            CallRejectionReason.RateLimited,
            retryAfterSeconds,
            "Too many tasks/update and tasks/cancel requests. Retry later.");

    private static string Wire(CallRejectionReason reason) => reason switch
    {
        CallRejectionReason.OwnerQueueFull => "owner_queue_full",
        CallRejectionReason.QueueWait => "queue_wait",
        CallRejectionReason.QueueFull => "queue_full",
        CallRejectionReason.RateLimited => "rate_limited",
        CallRejectionReason.Shed => "shed",
        CallRejectionReason.Fenced => "fenced",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    private McpProtocolException Create(CallRejectionReason reason, int retryAfterSeconds, string message)
    {
        metrics.CallRejected(reason);
        var exception = new McpProtocolException(message, McpErrorCode.InternalError);
        exception.Data["reason"] = Wire(reason);
        exception.Data["retryAfterSeconds"] = retryAfterSeconds;
        return exception;
    }
}
