using System.Diagnostics;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>
/// The control plane, registered through <c>AddMcpTasksControlPlane</c> over fakes and a fake clock.
/// Its threads are real: a test moves the clock in small steps and lets them react after each step.
/// Every wait is bounded in real time.
/// </summary>
internal sealed class ControlPlaneHarness : IAsyncDisposable
{
    /// <summary>The default step of the clock, below every interval under test.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan _realLimit = TimeSpan.FromSeconds(15);

    private readonly ServiceProvider _services;
    private readonly List<Gate> _gates = [];
    private readonly IHostedService _service;
    private readonly List<TaskCompletionSource> _pending = [];

    /// <param name="configure">Sets the options.</param>
    /// <param name="callback">
    /// When given, Execution's terminal notifier takes the place of <see cref="Notifier"/> and runs
    /// this callback. Everything else of Execution stays faked.
    /// </param>
    /// <param name="provider">Sets up the fake provider before anything is created from it.</param>
    /// <param name="broker">When given, the broker registered in DI: broker mode (HST-046).</param>
    /// <param name="tracing">The tracing helpers; by default nobody listens.</param>
    public ControlPlaneHarness(
        Action<DurableTasksOptions>? configure = null,
        Func<CallLog, IMcpTaskTerminalCallback>? callback = null,
        Action<FakeStorageProvider>? provider = null,
        Func<FakeTimeProvider, IMcpTaskSignalBroker>? broker = null,
        IMcpTasksTracing? tracing = null)
    {
        Time = new FakeTimeProvider();
        Log = new CallLog(Time);
        Provider = new FakeStorageProvider(Log);
        Control = new FakeControlStatements(Log);
        Executor = new FakeTaskExecutor(Log);
        Registry = new FakeCancellationRegistry(Log, Time);
        Slots = new FakeSlotAccounting(() => Options!);
        Metrics = new FakeMetrics(Log);
        Catalog = new FakeTaskToolCatalog();
        Notifier = new FakeTerminalNotifier(Log);
        provider?.Invoke(Provider);
        Broker = broker?.Invoke(Time);

        Logs = new FakeLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(Logs).SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace));
        if (Broker is not null)
        {
            services.AddSingleton(Broker);
        }

        if (callback is not null)
        {
            // Registered first, so that the fakes below take the place of its other services.
            services.AddMcpTasksExecution();
            services.AddSingleton<ITaskStatements>(new FakeTaskStatements(Log));
            services.AddSingleton<ITaskToolInvoker>(new FakeToolInvoker(Log));
            services.AddSingleton(callback(Log));
        }

        services.AddOptions<DurableTasksOptions>().Configure(o => configure?.Invoke(o));
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton<ITaskStorageProvider>(Provider);
        services.AddSingleton<IControlStatements>(Control);
        services.AddSingleton<ITaskExecutor>(Executor);
        services.AddSingleton<ICancellationRegistry>(Registry);
        services.AddSingleton<ISlotAccounting>(Slots);
        services.AddSingleton<IMcpTasksMetrics>(Metrics);
        services.AddSingleton<ITaskToolCatalog>(Catalog);
        services.AddSingleton<IMcpTasksTracing>(tracing ?? new FakeTracing());
        if (callback is null)
        {
            services.AddSingleton<ITerminalNotifier>(Notifier);
        }

        services.AddMcpTasksControlPlane();

        _services = services.BuildServiceProvider();
        Options = _services.GetRequiredService<IOptions<DurableTasksOptions>>().Value;
        State = _services.GetRequiredService<IInstanceState>();
        Drain = _services.GetRequiredService<IDrainControl>();
        Publisher = _services.GetRequiredService<ISignalPublisher>();
        Statistics = _services.GetRequiredService<IAdmissionStatisticsSource>();
        _service = Assert.Single(_services.GetServices<IHostedService>());
    }

    public FakeTimeProvider Time { get; }

    /// <summary>Every log entry of the control plane.</summary>
    public FakeLoggerProvider Logs { get; }

    public CallLog Log { get; }

    public FakeStorageProvider Provider { get; }

    public FakeControlStatements Control { get; }

    public FakeTaskExecutor Executor { get; }

    public FakeCancellationRegistry Registry { get; }

    public FakeSlotAccounting Slots { get; }

    public FakeMetrics Metrics { get; }

    public FakeTaskToolCatalog Catalog { get; }

    public DurableTasksOptions Options { get; }

    public FakeTerminalNotifier Notifier { get; }

    public IInstanceState State { get; }

    public IDrainControl Drain { get; }

    /// <summary>The broker registered in broker mode; null in polling mode.</summary>
    public IMcpTaskSignalBroker? Broker { get; }

    /// <summary>The broker as the in-memory test broker, in broker mode.</summary>
    public InMemorySignalBroker InMemoryBroker => Assert.IsType<InMemorySignalBroker>(Broker);

    public ISignalPublisher Publisher { get; }

    public IAdmissionStatisticsSource Statistics { get; }

    public long Now => Time.GetTimestamp();

    /// <summary>The time between two fake timestamps.</summary>
    public TimeSpan Between(long from, long to) => Time.GetElapsedTime(from, to);

    /// <summary>The fake timestamp that lies <paramref name="span"/> after <paramref name="from"/>.</summary>
    public long After(long from, TimeSpan span) => from + (long)(span.TotalSeconds * Time.TimestampFrequency);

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

    public async Task StartAsync()
    {
        var token = TestContext.Current.CancellationToken;
        if (_service is IHostedLifecycleService lifecycle)
        {
            await lifecycle.StartingAsync(token).WaitAsync(_realLimit, token);
        }

        await _service.StartAsync(token).WaitAsync(_realLimit, token);
        if (_service is IHostedLifecycleService started)
        {
            await started.StartedAsync(token).WaitAsync(_realLimit, token);
        }

        await SettleAsync();
    }

    /// <summary>Starts and waits until the instance has registered.</summary>
    public async Task StartActiveAsync()
    {
        await StartAsync();
        await RunUntilAsync(() => State.IsActive, TimeSpan.FromSeconds(10), "the instance to register");
    }

    /// <summary>The host's first stop call.</summary>
    public Task StoppingAsync() =>
        Assert.IsType<IHostedLifecycleService>(_service, exactMatch: false)
            .StoppingAsync(TestContext.Current.CancellationToken)
            .WaitAsync(_realLimit, TestContext.Current.CancellationToken);

    /// <summary>The host's stop call, on another thread so that the test can keep moving the clock.</summary>
    public Task StopAsync(CancellationToken shutdownToken) =>
        Task.Run(() => _service.StopAsync(shutdownToken), CancellationToken.None);

    /// <summary>Waits, without moving the clock, until the threads have stopped reacting.</summary>
    public async Task SettleAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var limit = Stopwatch.StartNew();
        long seen;
        do
        {
            seen = Time.Activity;
            await Task.Delay(15, token);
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
            if (limit.Elapsed > _realLimit)
            {
                Assert.Fail($"Timed out waiting for {what}, at fake timestamp {Now}.");
            }

            await Task.Delay(5, token);
        }
    }

    /// <summary>
    /// Waits, without moving the clock, until a heartbeat newer than <paramref name="previous"/> is
    /// recorded as successful, and returns its start as the instance recorded it. A fake records the
    /// call after the instance has read its start, by which time the clock may have moved one step.
    /// </summary>
    public async Task<long> RecordedStartAsync(long previous, Call heartbeat)
    {
        await WaitForAsync(() => State.LastHeartbeatStart > previous, "the success to be recorded");
        var start = State.LastHeartbeatStart!.Value;
        Assert.InRange(start, heartbeat.At - Step.Ticks, heartbeat.At);
        return start;
    }

    public async Task AdvanceAsync(TimeSpan step)
    {
        Time.Advance(step);
        await SettleAsync();
    }

    /// <summary>Moves the clock by <paramref name="duration"/> in steps.</summary>
    public async Task RunForAsync(TimeSpan duration, TimeSpan? step = null)
    {
        var size = step ?? Step;
        var left = duration;
        while (left > TimeSpan.Zero)
        {
            var next = left < size ? left : size;
            await AdvanceAsync(next);
            left -= next;
        }
    }

    /// <summary>
    /// Moves the clock to <paramref name="timestamp"/> in steps. Does nothing if it is already there.
    /// </summary>
    public Task RunToAsync(long timestamp, TimeSpan? step = null) =>
        RunForAsync(Between(Now, timestamp), step);

    /// <summary>
    /// Moves the clock in steps until the condition holds, at most <paramref name="limit"/> of fake
    /// time; fails otherwise.
    /// </summary>
    public async Task RunUntilAsync(Func<bool> condition, TimeSpan limit, string what, TimeSpan? step = null)
    {
        var size = step ?? Step;
        var end = After(Now, limit);
        await SettleAsync();
        while (!condition() && Now < end)
        {
            await AdvanceAsync(size);
        }

        await WaitForAsync(condition, $"{what} (within {limit} of fake time)");
    }

    /// <summary>Moves the clock until this many further calls of the name have begun.</summary>
    public Task RunUntilMoreAsync(string name, int more, TimeSpan? limit = null)
    {
        var target = Log.Count(name) + more;
        return RunUntilAsync(
            () => Log.Count(name) >= target,
            limit ?? TimeSpan.FromSeconds(30),
            $"{more} more calls of {name}");
    }

    public async ValueTask DisposeAsync()
    {
        // Release everything a thread may be blocked on, then stop without waiting for the drain.
        Control.OnMarkDead = static (_, _) => { };
        foreach (var gate in _gates)
        {
            gate.Release();
        }

        foreach (var pending in _pending)
        {
            pending.TrySetResult();
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        try
        {
            await StopAsync(cancelled.Token).WaitAsync(_realLimit, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // The host's shutdown token was already cancelled.
        }

        await _services.DisposeAsync();
    }
}
