using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>One HTTP reply with the JSON-RPC parts that were found in the body.</summary>
public sealed class Reply
{
    public Reply(int status, string body, string? challenge, string? contentType)
    {
        Status = status;
        Body = body;
        Challenge = challenge;
        ContentType = contentType;
        var json = body.TrimStart().StartsWith('{')
            ? body
            : body.Split('\n').LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..];
        if (json is null)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                ErrorCode = error.GetProperty("code").GetInt32();
                ErrorMessage = error.TryGetProperty("message", out var m) ? m.GetString() : null;
            }
            else if (root.TryGetProperty("result", out var result))
            {
                Result = result.Clone();
            }
        }
        catch (JsonException)
        {
            // not JSON-RPC
        }
    }

    public int Status { get; }

    public string Body { get; }

    public string? Challenge { get; }

    public string? ContentType { get; }

    public JsonElement? Result { get; }

    public int? ErrorCode { get; }

    public string? ErrorMessage { get; }

    public string? TaskId => Prop("taskId");

    public string? TaskStatus => Prop("status");

    /// <summary>Text of the first content block of the tool result of a completed task.</summary>
    public string? ResultText =>
        Result is { } r && r.TryGetProperty("result", out var tool)
        && tool.TryGetProperty("content", out var content) && content.GetArrayLength() > 0
        && content[0].TryGetProperty("text", out var text)
            ? text.GetString()
            : null;

    public bool ToolIsError =>
        Result is { } r && r.TryGetProperty("result", out var tool)
        && tool.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;

    private string? Prop(string name) =>
        Result is { } r && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>A bare MCP client over stateless Streamable HTTP (shapes as in tests/McpTasks.SystemTests) with a bearer token.</summary>
public sealed class McpHttp(Uri baseUri) : IDisposable
{
    private const string Revision = "2026-07-28";

    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private long _id;

    /// <summary>The <c>Authorization</c> header value to send; null sends none. A token is sent as <c>Bearer</c>.</summary>
    public Task<Reply> SendAsync(
        string method,
        string name,
        JsonObject parameters,
        string? token,
        IReadOnlyDictionary<string, string>? headers = null,
        string? query = null,
        string? authorization = null)
    {
        parameters["_meta"] = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = Revision,
            ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "auth-sample-tests", ["version"] = "1" },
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

        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/mcp" + query))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", Revision);
        request.Headers.Add("Mcp-Method", method);
        request.Headers.Add("Mcp-Name", name);
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }
        else if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        return ReadAsync(request);
    }

    public Task<Reply> CallToolAsync(
        string tool,
        JsonObject arguments,
        string? token,
        IReadOnlyDictionary<string, string>? headers = null,
        string? query = null,
        string? authorization = null) =>
        SendAsync(
            "tools/call",
            tool,
            new JsonObject { ["name"] = tool, ["arguments"] = arguments },
            token,
            headers,
            query,
            authorization);

    public Task<Reply> SleepAsync(int seconds, string? token, IReadOnlyDictionary<string, string>? headers = null) =>
        CallToolAsync("sleep", new JsonObject { ["seconds"] = seconds }, token, headers);

    public Task<Reply> GetAsync(string taskId, string? token) =>
        SendAsync("tasks/get", taskId, new JsonObject { ["taskId"] = taskId }, token);

    public Task<Reply> CancelAsync(string taskId, string? token) =>
        SendAsync("tasks/cancel", taskId, new JsonObject { ["taskId"] = taskId }, token);

    public Task<Reply> WaitForStatusAsync(string taskId, string token, params string[] statuses) =>
        WaitForStatusAsync(taskId, token, PollTimeout, statuses);

    /// <summary>
    /// Polls tasks/get every 200 ms (never the server's pollInterval advice, which is 5-30 s for queued tasks)
    /// until a status in <paramref name="statuses"/> is seen. The limit covers the time the tool runs plus queueing
    /// and warm-up on a loaded runner; on expiry the failure names the last status and body seen.
    /// </summary>
    public async Task<Reply> WaitForStatusAsync(string taskId, string token, TimeSpan limit, params string[] statuses)
    {
        using var cts = new CancellationTokenSource(limit);
        Reply? last = null;
        var polls = 0;
        try
        {
            while (true)
            {
                last = await GetAsync(taskId, token);
                polls++;
                if (last.TaskStatus is { } status && statuses.Contains(status))
                {
                    return last;
                }

                await Task.Delay(200, cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Task {taskId} did not reach [{string.Join(", ", statuses)}] within {limit.TotalSeconds:0} s after {polls} polls; "
                + $"last status '{last?.TaskStatus ?? "(none)"}', HTTP {last?.Status}, body: {last?.Body}");
        }
    }

    /// <summary>A plain request to any path; returns status, body and content type.</summary>
    public async Task<Reply> GetPathAsync(string path, IReadOnlyDictionary<string, string>? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, path));
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        return await ReadAsync(request);
    }

    public void Dispose() => _http.Dispose();

    private async Task<Reply> ReadAsync(HttpRequestMessage request)
    {
        using (request)
        using (var response = await _http.SendAsync(request))
        {
            var body = await response.Content.ReadAsStringAsync();
            var challenge = response.Headers.WwwAuthenticate.Count == 0
                ? null
                : string.Join(", ", response.Headers.GetValues("WWW-Authenticate"));
            return new Reply((int)response.StatusCode, body, challenge, response.Content.Headers.ContentType?.MediaType);
        }
    }
}
