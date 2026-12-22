using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>The fixed limits of Protocol and the one derived from the options.</summary>
/// <remarks>PRO-079, PRO-082, PRO-083</remarks>
internal static class ProtocolLimits
{
    /// <summary>The longest issuer, and the longest subject, of an owner, in UTF-16 characters.</summary>
    public const int OwnerPartMaxLength = 400;

    /// <summary>The most answer keys one <c>tasks/update</c> may carry (PRO-079).</summary>
    public const int MaxAnswerKeys = 32;

    /// <summary>Added to the larger payload limit to give the largest body that is buffered.</summary>
    public const int BodyAllowanceBytes = 64 * 1024;

    /// <summary>The largest request body the protocol layer buffers.</summary>
    public static long MaxBufferedBodyBytes(DurableTasksOptions options) =>
        (long)Math.Max(options.MaxArgumentsBytes, options.MaxAnswerBytes) + BodyAllowanceBytes;
}
