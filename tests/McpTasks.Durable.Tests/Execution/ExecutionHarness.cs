using System.Diagnostics;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>
/// Execution, registered through <c>AddMcpTasksExecution</c> over fakes and a fake clock. Tools run
/// asynchronously: a test waits for what it expects, and lets the executor settle before asserting
/// that something did not happen. Every wait is bounded in real time.
/// </summary>
internal sealed class ExecutionHarness : IAsyncDisposable
{
    public static readonly TimeSpan RealLimit = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan _step = TimeSpan.FromMilliseconds(500);

    private readonly ServiceProvider _services;
    private readonly List<Gate> _gates = [];
    private readonly List<TaskCompletionSource> _pending = [];

    public ExecutionHarness(
        Action<DurableTasksOptions>? configure = null,
        bool withCallback = true,
        IMcpTasksTracing? tracing = null)
    {
        Time = new FakeTimeProvider();
        Log = new CallLog(Time);
        Provider = new FakeStorageProvider(Log);
        Statements = new FakeTaskStatements(Log);
        State = new FakeInstanceState(Time);
        Invoker = new FakeToolInvoker(Log);
        Callback = new FakeTerminalCallback(Log);
        Logs = new FakeLoggerProvider();

        var services = new ServiceCollection();
        services.AddOptions<DurableTasksOptions>().Configure(o => configure?.Invoke(o));
        services.AddSingleton<ILoggerProvider>(Logs);
        services.Configure<LoggerFilterOptions>(o => o.MinLevel = LogLevel.Trace);
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton<ITaskStorageProvider>(Provider);
        services.AddSingleton<ITaskStatements>(Statements);
        services.AddSingleton<IInstanceState>(State);
        Metrics = new FakeMetrics(Log);
        services.AddSingleton<IMcpTasksMetrics>(Metrics);
        services.AddSingleton<IMcpTasksTracing>(tracing ?? new FakeTracing());
        services.AddSingleton<ITaskToolInvoker>(Invoker);
        if (withCallback)
        {
            services.AddSingleton<IMcpTaskTerminalCallback>(Callback);
        }

        services.AddMcpTasksExecution();

        _services = services.BuildServiceProvider();
        Options = _services.GetRequiredService<IOptions<DurableTasksOptions>>().Value;
        Executor = _services.GetRequiredService<ITaskExecutor>();
        Registry = _services.GetRequiredService<ICancellationRegistry>();
        Slots = _services.GetRequiredService<ISlotAccounting>();
    }

    public FakeTimeProvider Time { get; }

    public CallLog Log { get; }

    public FakeStorageProvider Provider { get; }

    public FakeTaskStatements Statements { get; }

    public FakeInstanceState State { get; }

    public FakeToolInvoker Invoker { get; }

    public FakeTerminalCallback Callback { get; }

    public FakeLoggerProvider Logs { get; }

    public FakeMetrics Metrics { get; }

    public ITerminalNotifier Notifier => _services.GetRequiredService<ITerminalNotifier>();

    public DurableTasksOptions Options { get; }

    public ITaskExecutor Executor { get; }

    public ICancellationRegistry Registry { get; }

    public ISlotAccounting Slots { get; }

    public long Now => Time.GetTimestamp();

    /// <summary>The move calls, oldest first, whatever their outcome.</summary>
    public IReadOnlyList<Call> MoveCalls => Log.Of(Calls.Move);

    /// <summary>The requests of the move calls, oldest first.</summary>
    public IReadOnlyList<MoveRequest> Moves => [.. MoveCalls.Select(c => c.Argument<MoveRequest>(1))];

    public IReadOnlyList<MoveRequest> MovesOf(Guid taskId) => [.. Moves.Where(m => m.TaskId == taskId)];

    /// <summary>A result of exactly this many bytes, none of them zero.</summary>
    public static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)'x');
        return bytes;
    }

    public static ClaimedTask NewTask() =>
        new(StorageIds.NewTaskId(), "request"u8.ToArray(), "tool", "1");

    public ClaimedTask Start()
    {
        var task = NewTask();
        Executor.Start(task);
        return task;
    }

    /// <summary>Starts a task and waits until its tool runs.</summary>
    public async Task<ToolRun> StartRunningAsync()
    {
        var task = Start();
        return await RunOfAsync(task.TaskId);
    }

    public async Task<ToolRun> RunOfAsync(Guid taskId)
    {
        await WaitForAsync(() => Invoker.RunOf(taskId) is not null, "the tool to be invoked");
        return Invoker.RunOf(taskId)!;
    }

    public bool HasEntry(Guid taskId) => Registry.Snapshot().Any(e => e.TaskId == taskId);

    /// <summary>
    /// Waits until the registry entry is gone, which says this instance will write nothing more for
    /// the task, and lets the executor settle.
    /// </summary>
    public async Task EndedAsync(Guid taskId)
    {
        await WaitForAsync(() => !HasEntry(taskId), "the registry entry to be removed");
        await SettleAsync();
    }

    /// <summary>The one move of a task, once it has been issued.</summary>
    public async Task<MoveRequest> MoveOfAsync(Guid taskId)
    {
        await EndedAsync(taskId);
        return Assert.Single(MovesOf(taskId));
    }

    /// <summary>The drain-deadline end, on another thread so that the test can keep moving.</summary>
    public Task DrainAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            () => Executor.CancelAndFailAllAsync(TaskTerminalReason.Drained, cancellationToken),
            CancellationToken.None);

    /// <summary>A gate that is released when the harness is disposed, at the latest.</summary>
    public Gate NewGate()
    {
        var gate = new Gate();
        _gates.Add(gate);
        return gate;
    }

    /// <summary>A task that stays incomplete until the test completes it or ends.</summary>
    public TaskCompletionSource NewPendingTask()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(source);
        return source;
    }

    /// <summary>Waits, without moving the clock, until the executor has stopped reacting.</summary>
    public async Task SettleAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var limit = Stopwatch.StartNew();
        long seen;
        do
        {
            seen = Time.Activity;
            await Task.Delay(30, token);
        }
        while (seen != Time.Activity && limit.Elapsed < TimeSpan.FromSeconds(2));
    }

    /// <summary>Waits, without moving the clock, until the condition holds.</summary>
    public async Task WaitForAsync(Func<bool> condition, string what)
    {
        var token = TestContext.Current.CancellationToken;
        var limit = Stopwatch.StartNew();
        while (!condition())
        {
            if (limit.Elapsed > RealLimit)
            {
                Assert.Fail($"Timed out waiting for {what}, at fake timestamp {Now}.");
            }

            await Task.Delay(5, token);
        }
    }

    public async Task AdvanceAsync(TimeSpan step)
    {
        Time.Advance(step);
        await SettleAsync();
    }

    /// <summary>Moves the clock by <paramref name="duration"/> in steps.</summary>
    public async Task RunForAsync(TimeSpan duration, TimeSpan? step = null)
    {
        var size = step ?? _step;
        var left = duration;
        await SettleAsync();
        while (left > TimeSpan.Zero)
        {
            var next = left < size ? left : size;
            await AdvanceAsync(next);
            left -= next;
        }
    }

    /// <summary>
    /// Moves the clock in steps until the condition holds, at most <paramref name="limit"/> of fake
    /// time; fails otherwise.
    /// </summary>
    public async Task RunUntilAsync(Func<bool> condition, TimeSpan limit, string what)
    {
        var end = Now + limit.Ticks;
        await SettleAsync();
        while (!condition() && Now < end)
        {
            await AdvanceAsync(_step);
        }

        await WaitForAsync(condition, $"{what} (within {limit} of fake time)");
    }

    public async ValueTask DisposeAsync()
    {
        // Release everything the executor may be blocked on.
        foreach (var gate in _gates)
        {
            gate.Release();
        }

        foreach (var pending in _pending)
        {
            pending.TrySetResult();
        }

        foreach (var run in Invoker.Runs)
        {
            run.Throw(new OperationCanceledException());
        }

        await _services.DisposeAsync().AsTask().WaitAsync(RealLimit, CancellationToken.None);
        State.Dispose();
    }
}
