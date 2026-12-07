using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>A reply as it would be on the wire: a result or an error.</summary>
internal sealed record McpReply(JsonObject? Result, JsonObject? Error)
{
    public JsonObject Success =>
        Result ?? throw new InvalidOperationException($"The request failed: {Error?.ToJsonString()}");

    public JsonObject Failure =>
        Error ?? throw new InvalidOperationException($"The request succeeded: {Result?.ToJsonString()}");

    public int Code => Failure["code"]!.GetValue<int>();

    public string Message => Failure["message"]!.GetValue<string>();

    public JsonObject? Data => Failure["data"] as JsonObject;
}

/// <summary>
/// One in-memory session with an <see cref="McpServer"/> built from the resolved server options. It
/// sends raw JSON-RPC requests, so that a test controls the request metadata.
/// </summary>
internal sealed class McpTestConnection : ITransport
{
    public const string CurrentVersion = "2026-07-28";
    public const string TasksExtension = "io.modelcontextprotocol/tasks";

    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(20);

    private readonly Channel<JsonRpcMessage> _toServer = Channel.CreateUnbounded<JsonRpcMessage>();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<McpReply>> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private McpServer? _server;
    private Task _run = Task.CompletedTask;
    private int _nextId;

    private readonly ConcurrentQueue<JsonObject> _notifications = new();

    public ChannelReader<JsonRpcMessage> MessageReader => _toServer.Reader;

    public string? SessionId => null;

    /// <summary>The notifications the server has sent, as on the wire, oldest first.</summary>
    public IReadOnlyList<JsonObject> Notifications => [.. _notifications];

    /// <summary>The id of the latest request sent.</summary>
    public int LastRequestId => Volatile.Read(ref _nextId);

    /// <summary>Tells the server that the client gave up on a request.</summary>
    public async Task CancelRequestAsync(int requestId) =>
        await _toServer.Writer.WriteAsync(
            new JsonRpcNotification
            {
                Method = "notifications/cancelled",
                Params = new JsonObject { ["requestId"] = requestId, ["_meta"] = Meta() },
            },
            TestContext.Current.CancellationToken);

    public static McpTestConnection Open(IServiceProvider services, McpServerOptions options)
    {
        var connection = new McpTestConnection();
        connection._server = McpServer.Create(
            connection,
            options,
            services.GetRequiredService<ILoggerFactory>(),
            services);
        connection._run = Task.Run(() => connection._server.RunAsync(connection._stop.Token));
        return connection;
    }

    /// <summary>The request metadata of a 2026-07-28 client.</summary>
    public static JsonObject Meta(bool tasks = true, string version = CurrentVersion)
    {
        var capabilities = new JsonObject
        {
            ["elicitation"] = new JsonObject { ["form"] = new JsonObject() },
            ["sampling"] = new JsonObject(),
            ["roots"] = new JsonObject(),
        };
        if (tasks)
        {
            capabilities["extensions"] = new JsonObject { [TasksExtension] = new JsonObject() };
        }

        return new JsonObject
        {
            [MetaKeys.ProtocolVersion] = version,
            [MetaKeys.ClientInfo] = new JsonObject { ["name"] = "tests", ["version"] = "1.0" },
            [MetaKeys.ClientCapabilities] = capabilities,
        };
    }

    /// <summary>Sends a request; the task completes with its reply.</summary>
    public async Task<McpReply> SendAsync(string method, JsonObject parameters, ClaimsPrincipal? user = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<McpReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = completion;

        var request = new JsonRpcRequest
        {
            Id = new RequestId(id),
            Method = method,
            Params = parameters,
        };
        if (user is not null)
        {
            request.Context = new JsonRpcMessageContext { User = user };
        }

        await _toServer.Writer.WriteAsync(request, TestContext.Current.CancellationToken);
        return await completion.Task.WaitAsync(_limit, TestContext.Current.CancellationToken);
    }

    /// <summary>The handshake of a client of a revision before 2026-07-28, declaring tasks.</summary>
    public async Task InitializeOldClientAsync(string version = "2025-11-25")
    {
        var capabilities = Meta()[MetaKeys.ClientCapabilities]!.DeepClone();
        _ = (await SendAsync(
            "initialize",
            new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = capabilities,
                ["clientInfo"] = new JsonObject { ["name"] = "tests", ["version"] = "1.0" },
            })).Success;
        await _toServer.Writer.WriteAsync(
            new JsonRpcNotification { Method = "notifications/initialized" },
            TestContext.Current.CancellationToken);
    }

    public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        var wire = JsonSerializer.SerializeToNode(
            message,
            McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))!.AsObject();
        if (wire["id"] is { } id
            && (wire.ContainsKey("result") || wire.ContainsKey("error"))
            && _pending.TryRemove(id.ToString(), out var completion))
        {
            completion.TrySetResult(new McpReply(
                wire["result"]?.DeepClone() as JsonObject,
                wire["error"]?.DeepClone() as JsonObject));
        }
        else if (!wire.ContainsKey("id") && wire.ContainsKey("method"))
        {
            _notifications.Enqueue(wire);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        await _stop.CancelAsync();
        _toServer.Writer.TryComplete();
        try
        {
            await _run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            // The session ends with the test; a handler a test left hanging must not fail it.
        }
    }
}
