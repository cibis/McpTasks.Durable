using System.Runtime.CompilerServices;
using McpTasks.Durable.Protocol.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using ModelContextProtocol.AspNetCore;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Answers a request for an endpoint of the SDK's <c>MapMcp</c> with HTTP 403 when it has an
/// <c>Origin</c> header that is not allowed (DNS rebinding). Part of routing, so the host adds
/// nothing and its other endpoints are not affected.
/// </summary>
/// <remarks>PRO-060</remarks>
internal sealed class OriginPolicy(IOptions<OriginCheckOptions> options) : MatcherPolicy, IEndpointSelectorPolicy
{
    // Anonymous, so that no authorization policy of the host answers instead of the 403.
    private static readonly Endpoint Refused = new(
        static context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        },
        new EndpointMetadataCollection(new AllowAnonymousAttribute()),
        "MCP request refused: Origin not allowed");

    /// <summary>Last, after every policy that picks between candidates.</summary>
    public override int Order => int.MaxValue;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => endpoints.Any(IsMcp);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(candidates);
        if (!httpContext.Request.Headers.TryGetValue(HeaderNames.Origin, out var origin)
            || (origin.Count == 1
                && options.Value.AllowedOrigins.Contains(origin[0]!, StringComparer.OrdinalIgnoreCase)))
        {
            return Task.CompletedTask;
        }

        for (var index = 0; index < candidates.Count; index++)
        {
            if (candidates.IsValidCandidate(index) && IsMcp(candidates[index].Endpoint))
            {
                candidates.ReplaceEndpoint(index, Refused, candidates[index].Values);
            }
        }

        return Task.CompletedTask;
    }

    // The SDK marks its endpoints with no type of its own. Its handlers are async methods, and the
    // compiler's attribute on them stays in the metadata, also when an endpoint filter wraps the
    // delegate. The SDK version is pinned (DD-9).
    internal static bool IsMcp(Endpoint endpoint) =>
        endpoint.Metadata.GetOrderedMetadata<AsyncStateMachineAttribute>().Any(
            static attribute =>
                attribute.StateMachineType.Assembly == typeof(HttpServerTransportOptions).Assembly);
}
