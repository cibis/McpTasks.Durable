using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>A JSON-RPC error reply; a refusal carries <see cref="Reason"/> or <see cref="RetryAfterSeconds"/>.</summary>
public sealed record McpError(int Code, string Message, string? Reason, int? RetryAfterSeconds);

/// <summary>The reply to a request: a result or an error.</summary>
public sealed record McpReply(JsonElement? Result, McpError? Error, int HttpStatus)
{
    public string? TaskId => Text("taskId");

    public string? Status => Text("status");

    public string? StatusMessage => Text("statusMessage");

    public int? PollIntervalMs =>
        Result is { } result && result.TryGetProperty("pollIntervalMs", out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    /// <summary>The text of the first content block of a completed task's tool result.</summary>
    public string? ResultText =>
        Result is { } result
        && result.TryGetProperty("result", out var tool)
        && tool.TryGetProperty("content", out var content)
        && content.GetArrayLength() > 0
        && content[0].TryGetProperty("text", out var text)
            ? text.GetString()
            : null;

    /// <summary><c>error.data.reason</c> of a failed task.</summary>
    public string? FailureReason =>
        Result is { } result
        && result.TryGetProperty("error", out var error)
        && error.TryGetProperty("data", out var data)
        && data.TryGetProperty("reason", out var reason)
            ? reason.GetString()
            : null;

    private string? Text(string name) =>
        Result is { } result && result.TryGetProperty(name, out var value) ? value.GetString() : null;
}

/// <summary>
/// A bare MCP client for the sample server over stateless Streamable HTTP, as its README describes
/// ("Calling it"). The wire shapes are those of Protocol/Contracts/README.md.
/// </summary>
public sealed class McpClient : IDisposable
{
    private const string Revision = "2026-07-28";

    private readonly HttpClient _http;
    private long _id;

    public McpClient(TimeSpan? timeout = null)
    {
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30) })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
    }

    public Task<McpReply> SleepAsync(Uri app, string owner, int seconds, string marker, CancellationToken cancellationToken) =>
        SendAsync(
            app,
            owner,
            "tools/call",
            "sleep",
            new JsonObject
            {
                ["name"] = "sleep",
                ["arguments"] = new JsonObject { ["seconds"] = seconds, ["marker"] = marker },
            },
            cancellationToken);

    /// <summary>Calls <c>sleep</c> and requires a created task.</summary>
    public async Task<string> CreateSleepAsync(
        Uri app, string owner, int seconds, string marker, CancellationToken cancellationToken)
    {
        var reply = await SleepAsync(app, owner, seconds, marker, cancellationToken);
        return reply.TaskId
            ?? throw new InvalidOperationException($"tools/call created no task: HTTP {reply.HttpStatus} {reply.Error}");
    }

    public Task<McpReply> GetTaskAsync(Uri app, string owner, string taskId, CancellationToken cancellationToken) =>
        SendAsync(app, owner, "tasks/get", taskId, new JsonObject { ["taskId"] = taskId }, cancellationToken);

    public async Task<int> HealthAsync(Uri app, string probe, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(new Uri(app, $"/health/{probe}"), cancellationToken);
        return (int)response.StatusCode;
    }

    public void Dispose() => _http.Dispose();

    private async Task<McpReply> SendAsync(
        Uri app, string owner, string method, string name, JsonObject parameters, CancellationToken cancellationToken)
    {
        parameters["_meta"] = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = Revision,
            ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "system-tests", ["version"] = "1" },
            ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject
            {
                ["elicitation"] = new JsonObject(),
                ["extensions"] = new JsonObject { ["io.modelcontextprotocol/tasks"] = new JsonObject() },
            },
        };
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Interlocked.Increment(ref _id),
            ["method"] = method,
            ["params"] = parameters,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(app, "/mcp"));
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", Revision);
        request.Headers.Add("Mcp-Method", method);
        request.Headers.Add("Mcp-Name", name);
        request.Headers.Add("X-Sample-Owner", owner);

        using var response = await _http.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        return Parse(text, (int)response.StatusCode);
    }

    private static McpReply Parse(string text, int status)
    {
        // Plain JSON, or a server-sent event stream whose last data line is the reply.
        var json = text.TrimStart().StartsWith('{')
            ? text
            : text.Split('\n').LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..];
        if (json is null)
        {
            throw new InvalidOperationException($"HTTP {status} with no JSON-RPC reply: {text}");
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            string? reason = null;
            int? retryAfter = null;
            if (error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                reason = data.TryGetProperty("reason", out var r) ? r.GetString() : null;
                retryAfter = data.TryGetProperty("retryAfterSeconds", out var s) ? s.GetInt32() : null;
            }

            var message = error.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            return new McpReply(null, new McpError(error.GetProperty("code").GetInt32(), message, reason, retryAfter), status);
        }

        return new McpReply(root.GetProperty("result").Clone(), null, status);
    }
}
