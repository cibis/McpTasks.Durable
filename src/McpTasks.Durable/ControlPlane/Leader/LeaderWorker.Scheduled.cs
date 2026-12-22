using System.Collections.Concurrent;
using System.Data.Common;
using McpTasks.Durable.ControlPlane.Heartbeat;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.ControlPlane.Leader;

/// <summary>
/// The scheduled leader of broker mode: instead of the 5 s cycle the leader keeps timers in memory
/// (lease checks, task deadlines, the recurring wake-up check, clean-up, safety scan) and learns of new instances
/// and queued tasks on the broker's leader channel. Every instance finds the leader with one read at
/// each registration and again only at the current leader's lease end.
/// </summary>
/// <remarks>CTL-059, CTL-060, CTL-061, CTL-062, CTL-063, CTL-064, CTL-065, CTL-066</remarks>
internal sealed partial class LeaderWorker
{
    private const int TaskPageSize = 1_000;

    // Timers on database times fire this long after them, so the database's own comparison agrees.
    private static readonly TimeSpan DueMargin = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WakeUpCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WakeUpCheckAge = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupAtLeastEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SafetyScanInterval = TimeSpan.FromMinutes(30);

    private readonly IMcpTaskSignalBroker? _broker;

    // Leader-channel signals, handed from a broker thread to the leader's (CTL-060).
    private readonly ConcurrentQueue<McpTaskSignal> _inbox = new();

    // Used only by the leader's thread. A timer is due at the time in _dues; queue entries that no
    // longer match it are stale and skipped.
    private readonly PriorityQueue<Due, long> _timers = new();
    private readonly Dictionary<Due, long> _dues = [];
    private Guid _scheduledFor;
    private bool _leading;
    private IAsyncDisposable? _leaderSubscription;
    private DatabaseClock? _clock;
    private long? _cleanerRunStarted;
    private bool _backlogDue;

    private enum DueKind
    {
        Detect,
        Scan,
        Lease,
        Reap,
        Deadline,
        WakeUp,
        PlanCleanup,
        Cleanup,
        Subscribe,
    }

    private void RunScheduled(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var instanceId = _state.InstanceId;
            var now = _timeProvider.GetTimestamp();
            if (!_state.IsCurrent(instanceId))
            {
                // Not registered, fenced or drained: nothing is scheduled until a registration is current.
                StopSchedule(_scheduledFor);
                _scheduledFor = Guid.Empty;
                _thread.WaitUntil(ControlThread.After(_timeProvider, now, _options.ReaperInterval));
                continue;
            }

            if (_scheduledFor != instanceId)
            {
                StopSchedule(_scheduledFor);
                _scheduledFor = instanceId;
                AnnounceRegistration(instanceId, stop);
                Schedule(DueKind.Detect, Guid.Empty, now);
            }

            HandleLeaderSignals(instanceId, now);

            // After each cleaner run, once leading, as a step of its own (CTL-039, CTL-064).
            if (_backlogDue && _state.IsLeader)
            {
                _backlogDue = false;
                Step(CountBacklogAsync(stop), instanceId, stop);
                continue;
            }

            // A due timer comes before the next cleaner batch (CTL-036).
            if (TakeDue(now, out var due))
            {
                Step(RunDueAsync(due, instanceId, stop), instanceId, stop);
                continue;
            }

            if (_cleanerRunStarted is { } started)
            {
                Step(CleanStepAsync(started, stop), instanceId, stop);
                continue;
            }

            _thread.WaitUntil(NextDue(now));
        }

        StopSchedule(_scheduledFor);
    }

    // A failed step counts as a lost connection: the leadership, its timers and its subscription
    // end, and the leader is looked for again after the reaper interval (CTL-060).
    private void Step(Task step, Guid instanceId, CancellationToken stop)
    {
        try
        {
            step.GetAwaiter().GetResult();
        }
#pragma warning disable CA1031 // The thread must survive any failure; the next detection tries again.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _connectedSince = null;
            StopSchedule(instanceId);
            Schedule(DueKind.Detect, Guid.Empty, In(_options.ReaperInterval));
            if (!stop.IsCancellationRequested)
            {
                LogStepFailed(exception);
            }
        }
    }

    private Task RunDueAsync(Due due, Guid instanceId, CancellationToken stop) => due.Kind switch
    {
        DueKind.Detect => DetectAsync(instanceId, stop),
        DueKind.Scan => ScanAsync(instanceId, stop),
        DueKind.Lease => CheckLeaseAsync(due.Id, instanceId, stop),
        DueKind.Reap => ReapDueAsync(instanceId, stop),
        DueKind.Deadline => ExpireDueAsync(due.Id, instanceId, stop),
        DueKind.WakeUp => CheckStaleQueuedAsync(stop),
        DueKind.PlanCleanup => PlanCleanupAsync(stop),
        DueKind.Cleanup => StartCleanerRun(),
        DueKind.Subscribe => SubscribeLeaderAsync(instanceId, stop),
        _ => Task.CompletedTask,
    };

    // Sent once per registration; a failure is logged only (CTL-066).
    private void AnnounceRegistration(Guid instanceId, CancellationToken stop)
    {
        try
        {
            _signals
                .SendToLeaderAsync(new McpTaskSignal(McpTaskSignalKind.InstanceRegistered, instanceId), stop)
                .GetAwaiter()
                .GetResult();
        }
#pragma warning disable CA1031 // The leader's lease reads find the instance anyway.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (!stop.IsCancellationRequested)
            {
                LogRegistrationNotSent(exception);
            }
        }
    }

    // The leader check of broker mode: one read at each registration, and again at the leader's
    // lease end (CTL-059).
    private async Task DetectAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var live = await ReadLiveAsync(connection, cancellationToken).ConfigureAwait(false);
            if (live.LeaderId != instanceId)
            {
                Follow(live, instanceId);
                return;
            }

            // Becoming leader: the full check first, then the leader channel (CTL-060, CTL-065).
            _leading = true;
            _state.SetLeader(instanceId, true);
            Schedule(DueKind.Scan, Guid.Empty, _timeProvider.GetTimestamp());
        }
    }

    // Not the leader: stop leading if it did, and look again at the leader's lease end (CTL-059).
    private void Follow(LiveInstances live, Guid instanceId)
    {
        StopSchedule(instanceId);
        var leader = live.Instances.FirstOrDefault(lease => lease.InstanceId == live.LeaderId);
        Schedule(
            DueKind.Detect,
            Guid.Empty,
            leader is null ? In(_options.ReaperInterval) : DueAt(leader.LeaseExpiresAt));
    }

    // On becoming leader and every 30 minutes: rebuilds every timer from the database (CTL-065).
    private async Task ScanAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var live = await ReadLiveAsync(connection, cancellationToken).ConfigureAwait(false);
            if (live.LeaderId != instanceId)
            {
                Follow(live, instanceId);
                return;
            }

            RemoveAll(DueKind.Lease);
            ScheduleLeaseChecks(live, instanceId);

            // Tasks of instances that died before this one led (CTL-061).
            if (!await ReapAsync(connection, instanceId, cancellationToken).ConfigureAwait(false))
            {
                Schedule(DueKind.Reap, Guid.Empty, In(_options.ReaperInterval));
            }

            RemoveAll(DueKind.Deadline, DueKind.WakeUp);
            Guid? after = null;
            UnfinishedTasksPage page;
            do
            {
                page = await _statements
                    .ReadUnfinishedTasksAsync(connection, after, TaskPageSize, cancellationToken)
                    .ConfigureAwait(false);
                Reached(page.DatabaseNow);
                foreach (var task in page.Tasks)
                {
                    ScheduleTask(task.TaskId, task.ExpiresAt);
                    after = task.TaskId;
                }
            }
            while (page.Tasks.Count >= TaskPageSize);

            await PlanCleanupAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        Schedule(DueKind.Scan, Guid.Empty, In(SafetyScanInterval));
        Schedule(DueKind.WakeUp, Guid.Empty, In(WakeUpCheckInterval));
        if (_leaderSubscription is null)
        {
            Schedule(DueKind.Subscribe, Guid.Empty, _timeProvider.GetTimestamp());
        }

        // Drops the stale entries the rebuild left in the queue.
        _timers.Clear();
        foreach (var (due, at) in _dues)
        {
            _timers.Enqueue(due, at);
        }
    }

    // At an instance's lease end: renewed, check again at the new end; gone, reap (CTL-061).
    private async Task CheckLeaseAsync(Guid checkedId, Guid instanceId, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var live = await ReadLiveAsync(connection, cancellationToken).ConfigureAwait(false);
            if (live.LeaderId != instanceId)
            {
                Follow(live, instanceId);
                return;
            }

            if (live.Instances.FirstOrDefault(lease => lease.InstanceId == checkedId) is { } renewed)
            {
                Schedule(DueKind.Lease, checkedId, DueAt(renewed.LeaseExpiresAt));
            }
            else
            {
                Schedule(DueKind.Reap, Guid.Empty, _timeProvider.GetTimestamp());
            }

            // Instances whose registration signal was lost get a check too.
            ScheduleLeaseChecks(live, instanceId);
        }
    }

    // Reaper steps 1, 2 and 4 (and 3) as the cycle runs them, when CTL-031 allows (CTL-061).
    private async Task ReapDueAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (!await ReapAsync(connection, instanceId, cancellationToken).ConfigureAwait(false))
            {
                Schedule(DueKind.Reap, Guid.Empty, In(_options.ReaperInterval));
            }
        }
    }

    // At a task's expiry: reaper step 3, a conditional move (CTL-062).
    private async Task ExpireDueAsync(Guid taskId, Guid instanceId, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (!await ExpireAsync(connection, instanceId, cancellationToken).ConfigureAwait(false))
            {
                Schedule(DueKind.Deadline, taskId, In(_options.ReaperInterval));
            }
        }
    }

    // Every 10 s while leading: one read of the tools with a task queued for 30 s or more, and one
    // wake-up for each (CTL-063). A failed read or announce is logged only.
    private async Task CheckStaleQueuedAsync(CancellationToken cancellationToken)
    {
        Schedule(DueKind.WakeUp, Guid.Empty, In(WakeUpCheckInterval));
        StaleQueuedTools stale;
        try
        {
            var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                stale = await _statements
                    .ReadStaleQueuedToolsAsync(connection, WakeUpCheckAge, cancellationToken)
                    .ConfigureAwait(false);
                Reached(stale.DatabaseNow);
            }
        }
#pragma warning disable CA1031 // The next check reads again.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            LogStaleReadFailed(exception);
            return;
        }

        foreach (var toolName in stale.ToolNames)
        {
            try
            {
                await _signals.AnnounceWorkAsync(toolName, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The next check announces again.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    LogAnnounceFailed(exception, toolName);
                }
            }
        }
    }

    private async Task PlanCleanupAsync(CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await PlanCleanupAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    // The next cleaner run: at the earliest delete_after, at the latest in 10 minutes (CTL-064).
    private async Task PlanCleanupAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var earliest = await _statements.ReadEarliestDeleteAfterAsync(connection, cancellationToken).ConfigureAwait(false);
        Reached(earliest.DatabaseNow);
        var latest = In(CleanupAtLeastEvery);
        Schedule(
            DueKind.Cleanup,
            Guid.Empty,
            earliest.DeleteAfter is { } deleteAfter ? Math.Min(DueAt(deleteAfter), latest) : latest);
    }

    private Task StartCleanerRun()
    {
        _cleanerRunStarted ??= _timeProvider.GetTimestamp();
        return Task.CompletedTask;
    }

    // One batch of the run under way; its end is followed by the backlog count and the next plan
    // (CTL-036, CTL-039, CTL-064).
    private async Task CleanStepAsync(long started, CancellationToken cancellationToken)
    {
        if (!await CleanBatchAsync(started, cancellationToken).ConfigureAwait(false))
        {
            _cleanerRunStarted = null;
            _backlogDue = true;
            Schedule(DueKind.PlanCleanup, Guid.Empty, _timeProvider.GetTimestamp());
        }
    }

    // After the full check; a failure is logged and tried again after the reaper interval (CTL-060).
    private async Task SubscribeLeaderAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (_leaderSubscription is not null || !_leading)
        {
            return;
        }

        try
        {
            _leaderSubscription = await _broker!
                .SubscribeLeaderAsync((signal, _) => OnLeaderSignal(instanceId, signal), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogLeaderSubscribeFailed(exception);
            Schedule(DueKind.Subscribe, Guid.Empty, In(_options.ReaperInterval));
        }
    }

    // On a broker thread; never blocks and does no I/O.
    private Task OnLeaderSignal(Guid instanceId, McpTaskSignal signal)
    {
        if (_state.IsCurrent(instanceId))
        {
            _inbox.Enqueue(signal);
            _thread.Wake();
        }

        return Task.CompletedTask;
    }

    // Duplicates only move a timer (CTL-060).
    private void HandleLeaderSignals(Guid instanceId, long now)
    {
        while (_inbox.TryDequeue(out var signal))
        {
            if (!_leading)
            {
                continue;
            }

            switch (signal.Kind)
            {
                // Read the leases now: the new instance may take over the leadership.
                case McpTaskSignalKind.InstanceRegistered when signal.TaskId != instanceId:
                    Schedule(DueKind.Lease, signal.TaskId, now);
                    break;
                case McpTaskSignalKind.TaskQueued when signal.ExpiresAt is { } expiresAt:
                    ScheduleTask(signal.TaskId, expiresAt);
                    break;
            }
        }
    }

    // Ends the leadership of this schedule: timers, signals and the subscription go (CTL-060).
    private void StopSchedule(Guid instanceId)
    {
        _leading = false;
        StopLeading(instanceId);
        if (_leaderSubscription is { } subscription)
        {
            _leaderSubscription = null;
            try
            {
                subscription.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
#pragma warning disable CA1031 // A subscription that cannot be closed ends with the process or the broker's lock.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogLeaderSubscribeFailed(exception);
            }
        }

        _inbox.Clear();
        _dues.Clear();
        _timers.Clear();
        if (_cleanerRunStarted is not null)
        {
            _cleanerRunStarted = null;
            _backlogDue = true;
        }
    }

    private async Task<LiveInstances> ReadLiveAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var live = await _statements.ReadLiveInstancesAsync(connection, cancellationToken).ConfigureAwait(false);
        _connectedSince ??= _timeProvider.GetTimestamp();
        Reached(live.DatabaseNow);
        return live;
    }

    // Lease checks for the live instances that have none; the own lease is not checked.
    private void ScheduleLeaseChecks(LiveInstances live, Guid instanceId)
    {
        foreach (var lease in live.Instances)
        {
            if (lease.InstanceId != instanceId && !_dues.ContainsKey(new Due(DueKind.Lease, lease.InstanceId)))
            {
                Schedule(DueKind.Lease, lease.InstanceId, DueAt(lease.LeaseExpiresAt));
            }
        }
    }

    private void ScheduleTask(Guid taskId, DateTimeOffset expiresAt)
    {
        if (_clock is not null)
        {
            Schedule(DueKind.Deadline, taskId, DueAt(expiresAt));
        }
    }

    private void Schedule(DueKind kind, Guid id, long at)
    {
        var due = new Due(kind, id);
        _dues[due] = at;
        _timers.Enqueue(due, at);
    }

    private void RemoveAll(params DueKind[] kinds)
    {
        foreach (var due in _dues.Keys.Where(due => kinds.Contains(due.Kind)).ToList())
        {
            _dues.Remove(due);
        }
    }

    private bool TakeDue(long now, out Due due)
    {
        while (_timers.TryPeek(out due, out var at))
        {
            if (!_dues.TryGetValue(due, out var current) || current != at)
            {
                _timers.Dequeue();
                continue;
            }

            if (at > now)
            {
                break;
            }

            _timers.Dequeue();
            _dues.Remove(due);
            return true;
        }

        due = default;
        return false;
    }

    private long NextDue(long now)
    {
        while (_timers.TryPeek(out var due, out var at))
        {
            if (_dues.TryGetValue(due, out var current) && current == at)
            {
                return at;
            }

            _timers.Dequeue();
        }

        return ControlThread.After(_timeProvider, now, SafetyScanInterval);
    }

    // Database times become monotonic ones through the latest read: no wall clock is involved.
    private void Reached(DateTimeOffset databaseNow)
    {
        _state.MarkDatabaseReachable();
        _clock = new DatabaseClock(databaseNow, _timeProvider.GetTimestamp());
    }

    private long DueAt(DateTimeOffset databaseTime)
    {
        if (_clock is not { } clock)
        {
            return In(_options.ReaperInterval);
        }

        var delay = databaseTime - clock.DatabaseNow + DueMargin;
        return ControlThread.After(_timeProvider, clock.ReadAt, delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
    }

    private long In(TimeSpan delay) => ControlThread.After(_timeProvider, _timeProvider.GetTimestamp(), delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The leader could not be told that this instance started.")]
    private partial void LogRegistrationNotSent(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The leader could not read the stale queued tasks.")]
    private partial void LogStaleReadFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The leader channel could not be subscribed to or closed.")]
    private partial void LogLeaderSubscribeFailed(Exception exception);

    // A timer of the schedule.
    private readonly record struct Due(DueKind Kind, Guid Id);

    // The database's now at a read, and the monotonic time the read returned.
    private readonly record struct DatabaseClock(DateTimeOffset DatabaseNow, long ReadAt);
}
