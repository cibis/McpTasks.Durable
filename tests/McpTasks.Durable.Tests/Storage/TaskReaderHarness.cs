using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Storage;

/// <summary>
/// The read path, registered through <c>AddMcpTasksStorage</c> over a fake provider and a fake clock.
/// The fake database holds the snapshots a test puts into it and filters them by owner.
/// </summary>
internal sealed class TaskReaderHarness : IAsyncDisposable
{
    public const string Issuer = "issuer";

    public const string Subject = "subject";

    private readonly ServiceProvider _services;
    private readonly Dictionary<Guid, TaskSnapshot> _tasks = [];

    public TaskReaderHarness()
    {
        Time = new FakeTimeProvider();
        Log = new CallLog(Time);
        Provider = new FakeStorageProvider(Log);
        Statements = new FakeTaskStatements(Log);
        Provider.OnRead = (taskId, issuer, subject) =>
            _tasks.TryGetValue(taskId, out var task) && OwnerOf(task) == (issuer, subject) ? task : null;

        var services = new ServiceCollection();
        services.AddOptions<DurableTasksOptions>();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton<ITaskStorageProvider>(Provider);
        services.AddSingleton<IMcpTasksMetrics>(new FakeMetrics(Log));
        services.AddMcpTasksStorage();

        // Added after the registration, so that this one is resolved.
        services.AddSingleton<ITaskStatements>(Statements);

        _services = services.BuildServiceProvider();
        Reader = _services.GetRequiredService<ITaskReader>();
    }

    public FakeTimeProvider Time { get; }

    public CallLog Log { get; }

    public FakeStorageProvider Provider { get; }

    public FakeTaskStatements Statements { get; }

    public ITaskReader Reader { get; }

    /// <summary>How often the dialect read ran.</summary>
    public int DatabaseReads => Log.Count(Calls.Read);

    /// <summary>A finished task of the default owner, as the dialect read returns it.</summary>
    public static FinishedTaskSnapshot Finished(
        int? resultLength = 10,
        TimeSpan? lifetime = null,
        Guid? taskId = null)
    {
        var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var row = new FinishedTaskRow(
            taskId ?? StorageIds.NewTaskId(),
            Issuer,
            Subject,
            StorageIds.NewInstanceId(),
            "tool",
            TaskTerminalStatus.Completed,
            TaskTerminalReason.None,
            null,
            created,
            QueuedMs: 1,
            RunMs: 2,
            created.AddMinutes(1),
            resultLength is { } length ? new byte[length] : null,
            created.AddDays(1),
            created.AddDays(2));
        return new FinishedTaskSnapshot(row)
        {
            ResultLifetimeRemaining = lifetime ?? TimeSpan.FromHours(1),
        };
    }

    /// <summary>An active task of the default owner, as the dialect read returns it.</summary>
    public static ActiveTaskSnapshot Active(ActiveTaskStatus status)
    {
        var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var claimed = status != ActiveTaskStatus.Queued;
        var row = new ActiveTaskRow(
            StorageIds.NewTaskId(),
            Issuer,
            Subject,
            status,
            claimed ? StorageIds.NewInstanceId() : null,
            "tool",
            "1",
            "request"u8.ToArray(),
            null,
            created,
            claimed ? created.AddSeconds(5) : null,
            created,
            created.AddDays(1));
        return new ActiveTaskSnapshot(row) { RunningTime = claimed ? TimeSpan.FromSeconds(3) : null };
    }

    public static Guid IdOf(TaskSnapshot task) => task switch
    {
        ActiveTaskSnapshot active => active.Row.TaskId,
        FinishedTaskSnapshot finished => finished.Row.TaskId,
        _ => throw new ArgumentOutOfRangeException(nameof(task)),
    };

    /// <summary>Puts a task into the database, replacing the one with its id.</summary>
    public Guid Store(TaskSnapshot task)
    {
        var id = IdOf(task);
        _tasks[id] = task;
        return id;
    }

    public void Delete(Guid taskId) => _tasks.Remove(taskId);

    public Task<TaskSnapshot?> GetAsync(Guid taskId, string issuer = Issuer, string subject = Subject) =>
        Reader.GetAsync(taskId, issuer, subject, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    private static (string Issuer, string Subject) OwnerOf(TaskSnapshot task) => task switch
    {
        ActiveTaskSnapshot active => (active.Row.OwnerIssuer, active.Row.OwnerSubject),
        FinishedTaskSnapshot finished => (finished.Row.OwnerIssuer, finished.Row.OwnerSubject),
        _ => throw new ArgumentOutOfRangeException(nameof(task)),
    };
}
