using ModelContextProtocol.Protocol;

#pragma warning disable MCP9005 // Sampling and roots are deprecated, and a tool can still ask for them.

namespace McpTasks.Durable.Protocol.Replay;

/// <summary>
/// Whether the client that created a task declared support for an input request of its run. The SDK
/// skips these checks inside a task.
/// </summary>
/// <remarks>PRO-058</remarks>
internal static class InputSupport
{
    private const string UrlMode = "url";

    /// <param name="declared">The capabilities declared on the call that created the task.</param>
    /// <param name="request">The input request of the tool.</param>
    /// <exception cref="InvalidOperationException">
    /// The client did not declare support, as the SDK reports it outside a task.
    /// </exception>
    public static void Require(ClientCapabilities? declared, InputRequest request)
    {
        var refusal = request.Method switch
        {
            RequestMethods.ElicitationCreate => Elicitation(declared?.Elicitation, request),
            RequestMethods.SamplingCreateMessage => Sampling(declared?.Sampling, request),
            RequestMethods.RootsList => declared?.Roots is null ? "Client does not support roots." : null,
            var method => $"'{method}' cannot be sent to the client as an input request.",
        };

        if (refusal is not null)
        {
            throw new InvalidOperationException(refusal);
        }
    }

    // An empty capability object is read by the SDK as form mode only. A request without a mode is
    // a form request.
    private static string? Elicitation(ElicitationCapability? declared, InputRequest request)
    {
        if (declared is null)
        {
            return "Client does not support elicitation requests.";
        }

        if (request.ElicitationParams?.Mode == UrlMode)
        {
            return declared.Url is null ? "Client does not support URL mode elicitation requests." : null;
        }

        return declared.Form is null ? "Client does not support form mode elicitation requests." : null;
    }

    private static string? Sampling(SamplingCapability? declared, InputRequest request)
    {
        if (declared is null)
        {
            return "Client does not support sampling.";
        }

        var usesTools = request.SamplingParams is { Tools: not null } or { ToolChoice: not null };
        return usesTools && declared.Tools is null ? "Client does not support sampling with tools." : null;
    }
}
