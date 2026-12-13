using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace McpTasks.Conformance.Harness;

/// <summary>The reply to one MCP request, as it came over the wire.</summary>
internal sealed record McpReply(int HttpStatus, JsonObject? Result, McpError? Error, string Raw)
{
    /// <summary>How often the call was repeated after the retryable <c>signal_failed</c> error (CNF-016).</summary>
    public int SignalRetries { get; init; }

    public JsonObject RequireResult()
    {
        Assert.True(Result is not null, $"Expected a result. {this}");
        return Result!;
    }

    public McpError RequireError()
    {
        Assert.True(Error is not null, $"Expected a JSON-RPC error. {this}");
        return Error!;
    }

    public override string ToString() =>
        SignalRetries == 0
            ? $"HTTP {HttpStatus}: {Raw}"
            : $"HTTP {HttpStatus} after {SignalRetries} signal_failed retries: {Raw}";
}

/// <summary>A JSON-RPC error object.</summary>
internal sealed record McpError(int Code, string Message, JsonNode? Data);

/// <summary>The fields of a task, as a creation reply or <c>tasks/get</c> gave them.</summary>
internal sealed record TaskView(JsonObject Json)
{
    public const string Working = "working";
    public const string InputRequired = "input_required";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public string TaskId => Text("taskId") ?? Missing<string>("taskId");

    public string Status => Text("status") ?? Missing<string>("status");

    public string? StatusMessage => Text("statusMessage");

    public DateTimeOffset CreatedAt => Time("createdAt");

    public DateTimeOffset LastUpdatedAt => Time("lastUpdatedAt");

    public long? TtlMs => Number("ttlMs");

    public long? PollIntervalMs => Number("pollIntervalMs");

    public JsonObject? InputRequests => Json["inputRequests"] as JsonObject;

    public JsonObject? Result => Json["result"] as JsonObject;

    public JsonObject? Error => Json["error"] as JsonObject;

    public bool Ended => Status is Completed or Failed or Cancelled;

    /// <summary>The text of the first content block of the tool result.</summary>
    public string? ResultText => (string?)Result?["content"]?[0]?["text"];

    /// <summary>The key of the outstanding input request whose message is <paramref name="message"/>.</summary>
    public string InputKey(string message)
    {
        var found = InputRequests?
            .Where(request => (string?)request.Value?["params"]?["message"] == message)
            .Select(request => request.Key)
            .ToArray() ?? [];
        Assert.True(found.Length == 1, $"Expected one input request with message '{message}': {Json.ToJsonString()}");
        return found[0];
    }

    public override string ToString() => Json.ToJsonString();

    private string? Text(string name) => (string?)Json[name];

    private long? Number(string name) => Json[name] is { } node ? node.GetValue<long>() : null;

    private DateTimeOffset Time(string name) =>
        Text(name) is { } text
            ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : Missing<DateTimeOffset>(name);

    private T Missing<T>(string name)
    {
        Assert.Fail($"The task has no '{name}': {Json.ToJsonString()}");
        return default!;
    }
}
