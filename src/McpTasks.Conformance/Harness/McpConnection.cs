using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace McpTasks.Conformance.Harness;

/// <summary>The identity of one client of the suite.</summary>
internal sealed record Caller(string Issuer, string Subject)
{
    public static Caller Alice { get; } = new("https://issuer.conformance.test", "alice");

    public static Caller Bob { get; } = new("https://issuer.conformance.test", "bob");
}

/// <summary>
/// An MCP client of one instance for one caller, over Streamable HTTP. It sends each request itself and
/// keeps the reply as received, so that the tests can assert on the wire. With an <c>origin</c> it sends
/// that <c>Origin</c> header, as a browser does.
/// </summary>
internal sealed class McpConnection(HttpClient http, Uri endpoint, Caller caller, string? origin = null)
{
    public const string IssuerHeader = "X-Conformance-Issuer";
    public const string SubjectHeader = "X-Conformance-Subject";
    public const string TasksExtension = "io.modelcontextprotocol/tasks";
    public const string Revision = "2026-07-28";

    private static long s_requestId;

    /// <summary>Sends <c>tools/call</c> and returns the reply.</summary>
    public Task<McpReply> CallToolAsync(
        string tool,
        string key,
        JsonObject? arguments = null,
        bool declareTasks = true,
        string revision = Revision,
        bool declareElicitation = true)
    {
        var all = arguments?.DeepClone().AsObject() ?? [];
        all["key"] = key;
        var parameters = new JsonObject { ["name"] = tool, ["arguments"] = all };
        return SendAsync("tools/call", tool, parameters, declareTasks, revision, declareElicitation);
    }

    /// <summary>Calls a tool and requires that a task was created.</summary>
    public async Task<TaskView> CreateTaskAsync(
        string tool, string key, JsonObject? arguments = null, bool declareElicitation = true)
    {
        // A refusal "shed" (PRO-006, PRO-007) is retryable and creates no task: a pool that is cold or a
        // database that is far away can exceed the 2 s pool wait. The client retries after the stated time,
        // at most MaxAttempts calls; the last reply is what a failure shows. Other refusals are not retried.
        const int MaxAttempts = 3;
        var reply = await CallToolAsync(tool, key, arguments, declareElicitation: declareElicitation);
        for (var attempt = 1; attempt < MaxAttempts && IsShed(reply, out var retryAfter); attempt++)
        {
            await Task.Delay(retryAfter, TestContext.Current.CancellationToken);
            reply = await CallToolAsync(tool, key, arguments, declareElicitation: declareElicitation);
        }

        return RequireTask(reply);
    }

    private static bool IsShed(McpReply reply, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (reply.Error?.Data is not JsonObject data || (string?)data["reason"] != "shed")
        {
            return false;
        }

        var seconds = data["retryAfterSeconds"]?.GetValue<int>() ?? 5;
        retryAfter = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60));
        return true;
    }

    /// <summary>Like <see cref="CreateTaskAsync"/>, from a client that also declares one more capability.</summary>
    public async Task<TaskView> CreateTaskDeclaringAsync(string tool, string key, string capability)
    {
        var parameters = new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject { ["key"] = key } };
        var request = Request("tools/call", tool, parameters);

        request.Meta[McpRequest.CapabilitiesKey]![capability] = new JsonObject();
        return RequireTask(await SendAsync(request));
    }

    public Task<McpReply> GetAsync(string taskId) =>
        SendAsync("tasks/get", taskId, new JsonObject { ["taskId"] = taskId });

    public async Task<TaskView> ReadAsync(string taskId)
    {
        var task = new TaskView((await GetAsync(taskId)).RequireResult());
        Assert.Equal(taskId, task.TaskId);
        return task;
    }

    /// <summary>Sends <c>tasks/update</c>, answering each input request key with an accepted value.</summary>
    public Task<McpReply> UpdateAsync(string taskId, params (string Key, string Value)[] answers)
    {
        var responses = new JsonObject();
        foreach (var (key, value) in answers)
        {
            responses[key] = new JsonObject
            {
                ["action"] = "accept",
                ["content"] = new JsonObject { ["value"] = value },
            };
        }

        return UpdateRawAsync(taskId, responses);
    }

    /// <summary>Sends <c>tasks/update</c> with these input responses, whatever they hold.</summary>
    public Task<McpReply> UpdateRawAsync(string taskId, JsonObject inputResponses) =>
        RetrySignalFailedAsync(() => SendAsync(
            "tasks/update",
            taskId,
            new JsonObject { ["taskId"] = taskId, ["inputResponses"] = inputResponses.DeepClone() }));

    public Task<McpReply> CancelAsync(string taskId) =>
        RetrySignalFailedAsync(() => SendAsync("tasks/cancel", taskId, new JsonObject { ["taskId"] = taskId }));

    // CNF-016: in broker mode tasks/update and tasks/cancel may end with the retryable error of PRO-075,
    // which is safe to repeat. Like a client, the suite repeats the call after the stated time, at most
    // MaxSignalRetries times; the last reply, with the number of retries, is what a test sees.
    private static async Task<McpReply> RetrySignalFailedAsync(Func<Task<McpReply>> send)
    {
        const int MaxSignalRetries = 2;
        var reply = await send();
        var retries = 0;
        for (; retries < MaxSignalRetries && IsSignalFailed(reply, out var retryAfter); retries++)
        {
            await Task.Delay(retryAfter, TestContext.Current.CancellationToken);
            reply = await send();
        }

        return reply with { SignalRetries = retries };
    }

    private static bool IsSignalFailed(McpReply reply, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (reply.Error?.Data is not JsonObject data || (string?)data["reason"] != "signal_failed")
        {
            return false;
        }

        var seconds = data["retryAfterSeconds"]?.GetValue<int>() ?? 5;
        retryAfter = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60));
        return true;
    }

    public async Task<TaskView> WaitForAsync(
        string taskId, Func<TaskView, bool> condition, string expectation, TimeSpan? deadline = null) =>
        await Eventually.GetAsync(() => ReadAsync(taskId), condition, expectation, deadline);

    public Task<TaskView> WaitForStatusAsync(string taskId, string status, TimeSpan? deadline = null) =>
        WaitForAsync(taskId, task => task.Status == status, $"task {taskId} is '{status}'", deadline);

    /// <summary>Waits until the task asks for exactly this many answers.</summary>
    public Task<TaskView> WaitForInputAsync(string taskId, int requests = 1) =>
        WaitForAsync(
            taskId,
            task => task.Status == TaskView.InputRequired && task.InputRequests?.Count == requests,
            $"task {taskId} is 'input_required' with {requests} request(s)");

    /// <summary>
    /// A well-formed request of this client. <paramref name="name"/> is the value of <c>Mcp-Name</c>, or null
    /// for a method that has none.
    /// </summary>
    public static McpRequest Request(
        string method,
        string? name,
        JsonObject parameters,
        bool declareTasks = true,
        string revision = Revision,
        bool declareElicitation = true)
    {
        var capabilities = new JsonObject();
        if (declareElicitation)
        {
            capabilities["elicitation"] = new JsonObject { ["form"] = new JsonObject() };
        }

        if (declareTasks)
        {
            capabilities["extensions"] = new JsonObject { [TasksExtension] = new JsonObject() };
        }

        var id = Interlocked.Increment(ref s_requestId);
        parameters["_meta"] = new JsonObject
        {
            [McpRequest.VersionKey] = revision,
            [McpRequest.ClientInfoKey] = new JsonObject { ["name"] = "conformance", ["version"] = "1.0" },
            [McpRequest.CapabilitiesKey] = capabilities,
            ["progressToken"] = id,
        };
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        };
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [McpRequest.VersionHeader] = revision,
            [McpRequest.MethodHeader] = method,
        };
        if (name is not null)
        {
            headers[McpRequest.NameHeader] = name;
        }

        return new McpRequest(body, headers);
    }

    /// <summary>Sends the request as it is and returns the reply.</summary>
    public async Task<McpReply> SendAsync(McpRequest request)
    {
        using var message = ToHttp(request);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var response = await http.SendAsync(message, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var reply = response.Content.Headers.ContentType?.MediaType == "text/event-stream"
            ? EventData(text).Select(Parse).FirstOrDefault(IsReply)
            : Parse(text);

        return ToReply((int)response.StatusCode, reply, text);
    }

    /// <summary>
    /// Sends a request whose response stream may stay open, such as <c>subscriptions/listen</c>, and returns
    /// the first message of the reply, which is then closed. <see cref="McpReply.Raw"/> is that message.
    /// </summary>
    public async Task<McpReply> ListenAsync(McpRequest request)
    {
        using var message = ToHttp(request);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Eventually.Deadline);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        string text;
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var event_ = new StringBuilder();
            var hasData = false;
            while (await reader.ReadLineAsync(limit.Token) is { } line)
            {
                // Comment lines and blank lines before the first data do not end it.
                if (line.Length == 0 && hasData)
                {
                    break;
                }

                hasData |= line.StartsWith("data:", StringComparison.Ordinal);
                event_.Append(line).Append('\n');
            }

            text = EventData(event_.ToString()).FirstOrDefault() ?? string.Empty;
        }
        else
        {
            text = await response.Content.ReadAsStringAsync(limit.Token);
        }

        return ToReply((int)response.StatusCode, Parse(text), text);
    }

    private static TaskView RequireTask(McpReply reply)
    {
        var result = reply.RequireResult();
        Assert.Equal("task", (string?)result["resultType"]);
        return new TaskView(result);
    }

    private Task<McpReply> SendAsync(
        string method,
        string name,
        JsonObject parameters,
        bool declareTasks = true,
        string revision = Revision,
        bool declareElicitation = true) =>
        SendAsync(Request(method, name, parameters, declareTasks, revision, declareElicitation));

    private HttpRequestMessage ToHttp(McpRequest request)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(request.Body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        foreach (var (header, value) in request.Headers)
        {
            message.Headers.Add(header, value);
        }

        message.Headers.Add(IssuerHeader, caller.Issuer);
        message.Headers.Add(SubjectHeader, caller.Subject);
        if (origin is not null)
        {
            message.Headers.Add("Origin", origin);
        }

        return message;
    }

    private static McpReply ToReply(int status, JsonObject? message, string text)
    {
        if (message?["error"] is JsonObject error)
        {
            var parsed = new McpError(
                error["code"]!.GetValue<int>(), (string?)error["message"] ?? string.Empty, error["data"]?.DeepClone());
            RequireDefinedCode(parsed.Code, text);
            return new McpReply(status, null, parsed, text);
        }

        var result = message?["result"] as JsonObject;
        // The error object of a failed task is on the wire too.
        if (result?["error"]?["code"] is { } code)
        {
            RequireDefinedCode(code.GetValue<int>(), text);
        }

        return new McpReply(status, result, null, text);
    }

    // CNF-010: MCP reserves -32099 to -32020 and defines only -32020, -32021 and -32022 in it. Every reply
    // of every test passes here.
    private static void RequireDefinedCode(int code, string reply) =>
        Assert.False(
            code is >= -32099 and < -32022,
            $"Error code {code} is in the range reserved by MCP and not defined by it: {reply}");

    private static bool IsReply(JsonObject? message) =>
        message is not null && (message.ContainsKey("result") || message.ContainsKey("error"));

    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // The data of each server-sent event: its data lines joined, events separated by a blank line.
    private static IEnumerable<string> EventData(string stream)
    {
        var data = new StringBuilder();
        foreach (var line in stream.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Append(line.AsSpan(5).TrimStart(' ')).Append('\n');
            }
            else if (line.Length == 0 && data.Length > 0)
            {
                yield return data.ToString();
                data.Clear();
            }
        }

        if (data.Length > 0)
        {
            yield return data.ToString();
        }
    }
}
