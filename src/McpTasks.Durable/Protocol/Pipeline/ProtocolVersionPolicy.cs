using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// Answers a request for an endpoint of the SDK's <c>MapMcp</c> with HTTP 400 and <c>-32020</c> when its
/// <c>_meta</c> names a protocol revision of 2026-07-28 or later and its <c>MCP-Protocol-Version</c>
/// header is absent or names an older revision.
/// </summary>
/// <remarks>
/// The SDK (2.4.0, pinned by DD-9) compares the header with <c>_meta</c> only when the header names a
/// revision of 2026-07-28 or later; those requests are not touched here. The SDK's handler still serves
/// every request that passes, from the same body. A matcher policy, as for <c>Origin</c>, so the host
/// adds nothing, and the endpoint keeps its metadata, so the host's authorization still comes first.
/// <para>PRO-061</para>
/// </remarks>
internal sealed class ProtocolVersionPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    private const string VersionHeader = "MCP-Protocol-Version";
    private const string FirstPerRequestMetadataVersion = "2026-07-28";

    private static readonly JsonTypeInfo<JsonRpcMessage> MessageType =
        (JsonTypeInfo<JsonRpcMessage>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage));

    /// <summary>Last, after every policy that picks between candidates.</summary>
    public override int Order => int.MaxValue;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => endpoints.Any(OriginPolicy.IsMcp);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(candidates);
        if (!HttpMethods.IsPost(httpContext.Request.Method)
            || !IsAbsentOrOlder(httpContext.Request.Headers[VersionHeader].ToString()))
        {
            return Task.CompletedTask;
        }

        for (var index = 0; index < candidates.Count; index++)
        {
            if (candidates.IsValidCandidate(index)
                && candidates[index].Endpoint is RouteEndpoint { RequestDelegate: { } next } endpoint
                && OriginPolicy.IsMcp(endpoint))
            {
                var checkedEndpoint = new RouteEndpoint(
                    context => CheckAsync(context, next),
                    endpoint.RoutePattern,
                    endpoint.Order,
                    endpoint.Metadata,
                    endpoint.DisplayName);
                candidates.ReplaceEndpoint(index, checkedEndpoint, candidates[index].Values);
            }
        }

        return Task.CompletedTask;
    }

    // The older revisions the SDK implements. Any other value is the SDK's to refuse.
    private static bool IsAbsentOrOlder(string header) =>
        header is "" or "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25";

    private static async Task CheckAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!request.HasJsonContentType())
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Never more than the limit of PRO-082 in memory: a larger body is refused at the limit.
        var limit = ProtocolLimits.MaxBufferedBodyBytes(
            context.RequestServices.GetRequiredService<IOptions<DurableTasksOptions>>().Value);
        if (request.ContentLength > limit || await ReadBodyAsync(request.Body, limit, context.RequestAborted)
            .ConfigureAwait(false) is not { } body)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger<ProtocolVersionPolicy>()
                .BodyTooLarge(limit);
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        // A new stream for each reader: the request's pipe reader follows the stream it was made for.
        request.Body = new MemoryStream(body, writable: false);
        JsonRpcMessage? message = null;
        try
        {
            // Read as the SDK reads it, so that no encoding of the body passes one and not the other.
            message = await request.ReadFromJsonAsync(MessageType, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            // Not a message: the SDK answers it.
        }

        if (message is JsonRpcRequest call && NamesPerRequestMetadataVersion(call))
        {
            var refusal = new JsonRpcError
            {
                Id = call.Id,
                Error = new JsonRpcErrorDetail
                {
                    Code = (int)McpErrorCode.HeaderMismatch,
                    Message = $"Header mismatch: the {VersionHeader} header is missing or does not match "
                        + "the protocol version of the request body.",
                },
            };
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response
                .WriteAsJsonAsync<JsonRpcMessage>(refusal, MessageType, contentType: null, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        request.Body = new MemoryStream(body, writable: false);
        await next(context).ConfigureAwait(false);
    }

    /// <summary>The whole body, or null when it is longer than <paramref name="limit"/>; stops reading there.</summary>
    private static async Task<byte[]?> ReadBodyAsync(Stream body, long limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static bool NamesPerRequestMetadataVersion(JsonRpcRequest request) =>
        request.Params is JsonObject parameters
        && parameters["_meta"] is JsonObject meta
        && meta["io.modelcontextprotocol/protocolVersion"] is JsonValue value
        && value.TryGetValue<string>(out var version)
        && string.CompareOrdinal(version, FirstPerRequestMetadataVersion) >= 0;
}
