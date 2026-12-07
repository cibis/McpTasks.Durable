using ModelContextProtocol;

namespace McpTasks.Conformance.Harness;

/// <summary>Callers for which the McpTasks fixture's owner resolver fails (PRO-015).</summary>
internal static class ResolverFaults
{
    public const string ProtocolErrorSubject = "conformance-resolver-protocol-error";
    public const string ProtocolErrorMessage = "The conformance owner resolver refuses this caller.";
    public const McpErrorCode ProtocolErrorCode = McpErrorCode.InvalidRequest;

    public const string FailureSubject = "conformance-resolver-failure";
    public const string FailureDetail = "conformance-resolver-secret-detail";
}
