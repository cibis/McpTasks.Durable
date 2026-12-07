// Compiled into both provider test projects.
using System.Collections.Concurrent;
using System.Diagnostics;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.ControlPlane;
#else
namespace McpTasks.Durable.PostgreSql.Tests.ControlPlane;
#endif

/// <summary>
/// One instance: the control plane, registered through <c>AddMcpTasksControlPlane</c> over the
/// provider and the shared statements, on the system clock with shortened timers.
/// Execution is replaced by fakes that record what they are asked to do and run nothing.
/// </summary>
internal sealed class RunningControlPlane : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private readonly ServiceProvider _services;
    private readonly List<IHostedService> _hosted;
    private bool _started;

    public RunningControlPlane(
        string connectionString,
        Action<DurableTasksOptions>? configure = null,
        string? controlConnectionString = null)
    {
        var options = new DurableTasksOptions
        {
            HeartbeatIntervalSeconds = 1,
            LeaseSeconds = 30,
            SelfFenceAfterSeconds = 20,
            InstanceLoopInterval = TimeSpan.FromMilliseconds(100),
            IdleClaimInterval = TimeSpan.FromMilliseconds(200),
            ReaperInterval = TimeSpan.FromMilliseconds(500),
            ReaperReconnectGrace = TimeSpan.FromMilliseconds(500),
            AdmissionStatisticsInterval = TimeSpan.FromMilliseconds(500),
            CleanerInterval = TimeSpan.FromMilliseconds(500),
            TerminationGracePeriodSeconds = 0,
        };
        configure?.Invoke(options);
        ProviderDatabase.Select(options, connectionString, controlConnectionString);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(provider => options.StorageProviderFactory!(provider));
        services.AddMcpTasksTelemetry();
        services.AddMcpTasksStorage();
        services.AddSingleton<ITaskExecutor>(Executor);
        services.AddSingleton<ICancellationRegistry>(Registry);
        services.AddSingleton<ISlotAccounting>(new IdleSlots(options));
        services.AddSingleton<ITaskToolCatalog>(Catalog);
        services.AddSingleton<ITerminalNotifier>(Notifier);
        services.AddMcpTasksControlPlane();

        _services = services.BuildServiceProvider();
        State = _services.GetRequiredService<IInstanceState>();
        Statistics = _services.GetRequiredService<IAdmissionStatisticsSource>();
        _hosted = [.. _services.GetServices<IHostedService>()];
    }

    public RecordingExecutor Executor { get; } = new();

    public TestRegistry Registry { get; } = new();

    public TestCatalog Catalog { get; } = new();

    public RecordingNotifier Notifier { get; } = new();

    public IInstanceState State { get; }

    public IAdmissionStatisticsSource Statistics { get; }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async Task StartAsync()
    {
        _started = true;
        foreach (var service in _hosted.OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(Token);
        }

        foreach (var service in _hosted)
        {
            await service.StartAsync(Token);
        }

        foreach (var service in _hosted.OfType<IHostedLifecycleService>())
        {
            await service.StartedAsync(Token);
        }
    }

    /// <summary>Starts and waits until the instance has registered.</summary>
    public async Task StartActiveAsync()
    {
        await StartAsync();
        await UntilAsync(() => State.IsActive, "the instance to register");
    }

    /// <summary>Waits, with a deadline, until the condition holds.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Limit)
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_started)
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                foreach (var service in _hosted.OfType<IHostedLifecycleService>())
                {
                    await service.StoppingAsync(shutdown.Token);
                }

                foreach (var service in _hosted)
                {
                    await service.StopAsync(shutdown.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The drain did not end within the shutdown time, as with an unreachable database.
            }
        }

        await _services.DisposeAsync();
    }

    /// <summary>Records the calls with their time; starts nothing.</summary>
    internal sealed class RecordingExecutor : ITaskExecutor
    {
        public ConcurrentQueue<Guid> Started { get; } = new();

        public ConcurrentQueue<(Guid TaskId, Guid RequestId, long At)> Deliveries { get; } = new();

        public ConcurrentQueue<TaskTerminalReason> Failed { get; } = new();

        public ConcurrentQueue<(Guid TaskId, Guid InstanceId)> Abandoned { get; } = new();

        public void Start(ClaimedTask task) => Started.Enqueue(task.TaskId);

        public bool TryFailAbandoned(Guid taskId, Guid instanceId)
        {
            Abandoned.Enqueue((taskId, instanceId));
            return true;
        }

        public bool TryDeliverAnswer(Guid taskId, Guid requestId)
        {
            Deliveries.Enqueue((taskId, requestId, Stopwatch.GetTimestamp()));
            return true;
        }

        public Task CancelAndFailAllAsync(TaskTerminalReason reason, CancellationToken cancellationToken)
        {
            Failed.Enqueue(reason);
            return Task.CompletedTask;
        }
    }

    /// <summary>Records the tasks handed over for the terminal callback; runs nothing.</summary>
    internal sealed class RecordingNotifier : ITerminalNotifier
    {
        public ConcurrentQueue<(ReapedTask Task, Guid InstanceId)> Notified { get; } = new();

        public void Notify(ReapedTask task, Guid instanceId) => Notified.Enqueue((task, instanceId));
    }

    /// <summary>A registry whose entries the test adds. Cancelled entries stay, as a slow tool's do.</summary>
    internal sealed class TestRegistry : ICancellationRegistry
    {
        private readonly ConcurrentDictionary<Guid, CancellationRegistryEntry> _entries = new();

        public ConcurrentQueue<Guid> Cancelled { get; } = new();

        public void Add(Guid taskId) =>
            _entries[taskId] = new CancellationRegistryEntry(taskId, TimeProvider.System.GetTimestamp());

        public IReadOnlyList<CancellationRegistryEntry> Snapshot() => [.. _entries.Values];

        public void Cancel(Guid taskId) => Cancelled.Enqueue(taskId);

        public void CancelAll()
        {
            foreach (var taskId in _entries.Keys)
            {
                Cancelled.Enqueue(taskId);
            }
        }
    }

    /// <summary>No tools, so no claim, until the test names some.</summary>
    internal sealed class TestCatalog : ITaskToolCatalog
    {
        private volatile IReadOnlyCollection<string> _names = [];

        public IReadOnlyCollection<string> ToolNames
        {
            get => _names;
            set => _names = value;
        }
    }

    private sealed class IdleSlots(DurableTasksOptions options) : ISlotAccounting
    {
        public int RunningCount => 0;

        public int WaitingCount => 0;

        public int FreeRunningSlots => options.MaxConcurrentTasks;

        public int FreeWaitingSlots => options.MaxWaitingTasks;

        public int AnswersWaitingForSlot => 0;
    }
}
