using System.Security.Claims;
using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>What a test tool does when it runs.</summary>
internal delegate Task<CallToolResult> ToolBody(
    McpServer server,
    RequestContext<CallToolRequestParams> context,
    IProgress<ModelContextProtocol.ProgressNotificationValue> progress,
    CancellationToken cancellationToken);

/// <summary>
/// Protocol, registered through <c>AddMcpTasksProtocol</c> over fakes and a fake clock, with one tool
/// named <see cref="ToolName"/> whose body the test sets.
/// </summary>
internal sealed class ProtocolHarness : IAsyncDisposable
{
    public const string ToolName = "work";

    public static readonly TimeSpan RealLimit = TimeSpan.FromSeconds(15);

    /// <summary>The creation time the fake stores for an enqueued task.</summary>
    public static readonly DateTimeOffset StoredCreatedAt = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    private readonly ServiceProvider _services;
    private McpTestConnection? _connection;
    private int _toolRuns;

    public ProtocolHarness(
        Action<DurableTasksOptions>? configure = null,
        Action<IServiceCollection>? services = null,
        Action<IMcpServerBuilder>? beforeProtocol = null,
        Action<IMcpServerBuilder>? afterProtocol = null,
        bool withCallback = false,
        bool plain = false)
    {
        Time = new FakeTimeProvider();
        Log = new CallLog(Time);
        Provider = new FakeStorageProvider(Log);
        Statements = new FakeTaskStatements(Log);
        Reader = new FakeTaskReader(Log);
        Statistics = new FakeAdmissionStatistics(Log);
        State = new FakeInstanceState(Time);
        Metrics = new FakeMetrics(Log);
        Owners = new FakeOwnerResolver(Log);
        Executor = new FakeTaskExecutor(Log);
        Registry = new FakeCancellationRegistry(Log, Time);
        Callback = new FakeTerminalCallback(Log);
        Logs = new FakeLoggerProvider();

        // As Storage would: an enqueued task can be read, queued.
        Provider.OnEnqueue = task =>
        {
            Reader.Put(
                task.TaskId,
                task.OwnerIssuer,
                task.OwnerSubject,
                new ActiveTaskSnapshot(new ActiveTaskRow(
                    task.TaskId,
                    task.OwnerIssuer,
                    task.OwnerSubject,
                    ActiveTaskStatus.Queued,
                    null,
                    task.ToolName,
                    task.ToolVersion,
                    task.Request,
                    null,
                    StoredCreatedAt,
                    null,
                    StoredCreatedAt,
                    StoredCreatedAt + task.Ttl)));
            return Task.CompletedTask;
        };

        var collection = new ServiceCollection();
        collection.AddOptions<DurableTasksOptions>().Configure(o =>
        {
            o.AdmissionMaxWait = TimeSpan.FromMinutes(30);
            o.FinishedRetention = TimeSpan.FromHours(24);
            configure?.Invoke(o);
        });
        collection.AddLogging(logging => logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        collection.AddSingleton<TimeProvider>(Time);
        collection.AddSingleton<ITaskStorageProvider>(Provider);
        collection.AddSingleton<ITaskStatements>(Statements);
        collection.AddSingleton<ITaskReader>(Reader);
        collection.AddSingleton<IAdmissionStatisticsSource>(Statistics);
        collection.AddSingleton<IInstanceState>(State);
        collection.AddSingleton<IMcpTasksMetrics>(Metrics);
        // Nobody listens by default; a test that records spans registers its own after this (last wins).
        collection.AddSingleton<IMcpTasksTracing>(new FakeTracing());
        collection.AddSingleton<IMcpTaskOwnerResolver>(Owners);
        collection.AddSingleton<ITaskExecutor>(Executor);
        collection.AddSingleton<ICancellationRegistry>(Registry);
        if (withCallback)
        {
            collection.AddSingleton<IMcpTaskTerminalCallback>(Callback);
        }

        if (!plain)
        {
            // The key-ring protector, as UseDataProtection() gives a host; `plain` runs with no protector.
            collection.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            collection.AddSingleton<IMcpTaskRequestProtector>(
                sp => new KeyRingRequestProtector(sp.GetRequiredService<IDataProtectionProvider>()));
        }

        services?.Invoke(collection);

        var builder = collection.AddMcpServer().WithTools([CreateTool(ToolName)]);
        beforeProtocol?.Invoke(builder);
        builder.AddMcpTasksProtocol();
        afterProtocol?.Invoke(builder);

        Descriptors = collection;
        _services = collection.BuildServiceProvider();
    }

    /// <summary>The registrations of this harness, for a test that hosts them itself.</summary>
    public IServiceCollection Descriptors { get; }

    public FakeTimeProvider Time { get; }

    public CallLog Log { get; }

    public FakeStorageProvider Provider { get; }

    public FakeTaskStatements Statements { get; }

    public FakeTaskReader Reader { get; }

    public FakeAdmissionStatistics Statistics { get; }

    public FakeInstanceState State { get; }

    public FakeMetrics Metrics { get; }

    public FakeOwnerResolver Owners { get; }

    public FakeTaskExecutor Executor { get; }

    public FakeCancellationRegistry Registry { get; }

    public FakeTerminalCallback Callback { get; }

    public FakeLoggerProvider Logs { get; }

    public IServiceProvider Services => _services;

    /// <summary>How often a body of a harness tool was entered.</summary>
    public int ToolRuns => Volatile.Read(ref _toolRuns);

    /// <summary>The body of every harness tool; answers "done" by default.</summary>
    public ToolBody Tool { get; set; } = static (_, _, _, _) => Task.FromResult(TextResult("done"));

    public McpServerOptions ServerOptions => _services.GetRequiredService<IOptions<McpServerOptions>>().Value;

    public McpTestConnection Connection => _connection ??= McpTestConnection.Open(_services, ServerOptions);

    public IReadOnlyList<NewTask> Enqueued =>
        [.. Log.Of(Calls.Enqueue).Select(c => c.Argument<NewTask>(0))];

    /// <summary>Calls on the database: connections, dialect operations, shared statements and reads.</summary>
    public IReadOnlyList<Call> DatabaseCalls => Log.Of(
        Calls.OpenConnection,
        Calls.Enqueue,
        Calls.Read,
        Calls.ReaderGet,
        Calls.Move,
        Calls.WriteAnswer,
        Calls.Statistics,
        Calls.CountQueued,
        Calls.ReadEndedTask,
        Calls.ReadOutstandingInputRequests);

    public static CallToolResult TextResult(string text, bool isError = false) =>
        new() { Content = [new TextContentBlock { Text = text }], IsError = isError };

    public McpServerTool CreateTool(string name) => McpServerTool.Create(
        (McpServer server,
            RequestContext<CallToolRequestParams> context,
            IProgress<ModelContextProtocol.ProgressNotificationValue> progress,
            CancellationToken cancellationToken) =>
        {
            Interlocked.Increment(ref _toolRuns);
            return Tool(server, context, progress, cancellationToken);
        },
        new McpServerToolCreateOptions { Name = name });

    /// <summary>Starts the hosted services, as a host does: first the checks, then the start.</summary>
    public async Task StartAsync()
    {
        var hosted = _services.GetServices<IHostedService>().ToList();
        var cancellationToken = TestContext.Current.CancellationToken;
        foreach (var service in hosted.OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(cancellationToken);
        }

        foreach (var service in hosted)
        {
            await service.StartAsync(cancellationToken);
        }
    }

    public Task<McpReply> CallToolAsync(
        string tool = ToolName,
        JsonObject? arguments = null,
        JsonObject? meta = null,
        ClaimsPrincipal? user = null) =>
        Connection.SendAsync(
            "tools/call",
            new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = arguments ?? new JsonObject(),
                ["_meta"] = meta ?? McpTestConnection.Meta(),
            },
            user);

    public Task<McpReply> GetAsync(string taskId) => Connection.SendAsync(
        "tasks/get",
        new JsonObject { ["taskId"] = taskId, ["_meta"] = McpTestConnection.Meta() });

    public Task<McpReply> GetAsync(Guid taskId) => GetAsync(taskId.ToString("N"));

    public Task<McpReply> CancelAsync(string taskId) => Connection.SendAsync(
        "tasks/cancel",
        new JsonObject { ["taskId"] = taskId, ["_meta"] = McpTestConnection.Meta() });

    public Task<McpReply> UpdateAsync(string taskId, JsonObject inputResponses) => Connection.SendAsync(
        "tasks/update",
        new JsonObject
        {
            ["taskId"] = taskId,
            ["inputResponses"] = inputResponses,
            ["_meta"] = McpTestConnection.Meta(),
        });

    /// <summary>
    /// Admits a call and returns what a claim of its task would give: the stored request.
    /// </summary>
    public async Task<ClaimedTask> AdmitAsync(
        JsonObject? arguments = null,
        JsonObject? meta = null,
        ClaimsPrincipal? user = null,
        string tool = ToolName)
    {
        _ = (await CallToolAsync(tool, arguments, meta, user)).Success;
        var task = Enqueued[^1];
        return new ClaimedTask(task.TaskId, task.Request, task.ToolName, task.ToolVersion);
    }

    public Task<ToolOutcome> InvokeAsync(
        ClaimedTask task,
        ITaskInput? input = null,
        IProgress<string>? status = null,
        CancellationToken? invokerToken = null) =>
        _services.GetRequiredService<ITaskToolInvoker>().InvokeAsync(
            task,
            status ?? new RecordingProgress(),
            input ?? new RecordingInput(),
            invokerToken ?? TestContext.Current.CancellationToken);

    /// <summary>Waits, in real time and bounded, for something the code under test does.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (started.Elapsed > RealLimit)
            {
                throw new TimeoutException($"Never happened: {what}.");
            }

            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        await _services.DisposeAsync();
    }
}

/// <summary>Keeps every status message, on the reporting thread.</summary>
internal sealed class RecordingProgress : IProgress<string>
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

    public IReadOnlyList<string> Messages => [.. _messages];

    public void Report(string value) => _messages.Enqueue(value);
}

/// <summary>Records input requests and answers them as the test says; no answer by default.</summary>
internal sealed class RecordingInput : ITaskInput
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(Guid Id, byte[] Request)> _requests = new();

    public IReadOnlyList<(Guid Id, byte[] Request)> Requests => [.. _requests];

    public Func<Guid, CancellationToken, Task<ReadOnlyMemory<byte>?>> OnRequest { get; set; } =
        static (_, _) => Task.FromResult<ReadOnlyMemory<byte>?>(null);

    public Task<ReadOnlyMemory<byte>?> RequestAsync(
        Guid requestId,
        ReadOnlyMemory<byte> request,
        CancellationToken cancellationToken)
    {
        _requests.Enqueue((requestId, request.ToArray()));
        return OnRequest(requestId, cancellationToken);
    }
}
