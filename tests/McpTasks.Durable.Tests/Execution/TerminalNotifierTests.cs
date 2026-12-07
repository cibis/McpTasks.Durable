using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Execution;

/// <summary>The terminal callback of the tasks a reaper move ended (EXE-036).</summary>
public sealed class TerminalNotifierTests
{
    [Theory]
    [Trait("Req", "EXE-036")]
    [Trait("Req", "HST-031")]
    [InlineData(TaskTerminalReason.InstanceDead, true)]
    [InlineData(TaskTerminalReason.Fenced, true)]
    [InlineData(TaskTerminalReason.Drained, true)]
    [InlineData(TaskTerminalReason.Ttl, false)]
    public async Task Notify_ReapedTask_RunsTheCallbackWithItsDataAndNoDatabaseCall(
        TaskTerminalReason reason, bool ran)
    {
        await using var harness = new ExecutionHarness();
        var task = Reaped.One(reason, "the tool", ran ? TimeSpan.FromSeconds(7) : null);
        var leader = StorageIds.NewInstanceId();

        harness.Notifier.Notify(task, leader);
        await harness.WaitForAsync(() => harness.Callback.Contexts.Count == 1, "the terminal callback");
        await harness.RunForAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(
            new TerminalTaskContext
            {
                TaskId = task.TaskId,
                Owner = new McpTaskOwner(task.Ended.OwnerIssuer, task.Ended.OwnerSubject),
                ToolName = "the tool",
                Status = TaskTerminalStatus.Failed,
                Reason = reason,
                QueuedDuration = task.Ended.QueuedDuration,
                RunDuration = task.Ended.RunDuration,
                EndedAt = task.Ended.EndedAt,
                InstanceId = leader,
            },
            Assert.Single(harness.Callback.Contexts));
        Assert.Empty(harness.Log.Of(Calls.OpenConnection, Calls.ReadEndedTask, Calls.Move));
    }

    [Fact]
    [Trait("Req", "EXE-036")]
    public async Task Notify_CallbackThatBlocksItsThread_ReturnsAtOnceAndRunsElsewhere()
    {
        await using var harness = new ExecutionHarness();
        var gate = harness.NewGate();
        var thread = 0;
        harness.Callback.OnEnded = _ =>
        {
            Volatile.Write(ref thread, Environment.CurrentManagedThreadId);
            gate.Wait();
            return Task.CompletedTask;
        };
        var caller = 0;
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calling = new Thread(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            harness.Notifier.Notify(Reaped.One(TaskTerminalReason.Ttl), StorageIds.NewInstanceId());
            returned.SetResult();
        })
        {
            IsBackground = true,
        };

        calling.Start();

        await returned.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await harness.WaitForAsync(() => Volatile.Read(ref thread) != 0, "the callback");
        Assert.NotEqual(caller, Volatile.Read(ref thread));
        gate.Release();
    }

    [Fact]
    [Trait("Req", "EXE-036")]
    public async Task Notify_MoreThanSixteen_RunsSixteenAtOnceAndEveryOneInTheEnd()
    {
        await using var harness = new ExecutionHarness();
        var pending = new Queue<TaskCompletionSource>();
        var gate = new Lock();
        harness.Callback.OnEnded = _ =>
        {
            lock (gate)
            {
                var source = harness.NewPendingTask();
                pending.Enqueue(source);
                return source.Task;
            }
        };
        var tasks = Reaped.Many(TaskTerminalReason.Ttl, 40);

        foreach (var task in tasks)
        {
            harness.Notifier.Notify(task, StorageIds.NewInstanceId());
        }

        await harness.WaitForAsync(() => harness.Callback.Contexts.Count >= 16, "sixteen callbacks");
        await harness.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(16, harness.Callback.Contexts.Count);

        // Each one that finishes lets exactly the next one start.
        for (var finished = 1; finished <= 40; finished++)
        {
            TaskCompletionSource next;
            lock (gate)
            {
                next = pending.Dequeue();
            }

            next.SetResult();
            var started = Math.Min(40, 16 + finished);
            await harness.WaitForAsync(() => harness.Callback.Contexts.Count >= started, "the next callback");
            if (finished <= 3)
            {
                await harness.SettleAsync();
            }

            Assert.Equal(started, harness.Callback.Contexts.Count);
        }

        Assert.Equal(
            tasks.Select(task => task.TaskId).Order(),
            harness.Callback.Contexts.Select(context => context.TaskId).Order());
    }

    [Fact]
    [Trait("Req", "EXE-036")]
    [Trait("Req", "EXE-035")]
    public async Task Notify_SixteenStillRunning_DoesNotDelayTheCallbackOfAWonMove()
    {
        await using var harness = new ExecutionHarness();
        var blocked = harness.NewPendingTask();
        harness.Callback.OnEnded = context =>
            context.Reason == TaskTerminalReason.Ttl ? blocked.Task : Task.CompletedTask;
        foreach (var task in Reaped.Many(TaskTerminalReason.Ttl, 20))
        {
            harness.Notifier.Notify(task, StorageIds.NewInstanceId());
        }

        await harness.WaitForAsync(() => harness.Callback.Contexts.Count >= 16, "sixteen callbacks");
        var run = await harness.StartRunningAsync();
        run.Return("done"u8.ToArray());

        await harness.WaitForAsync(
            () => harness.Callback.Contexts.Any(context => context.TaskId == run.Task.TaskId),
            "the callback of the won move");
        blocked.SetResult();
    }

    [Theory]
    [Trait("Req", "EXE-036")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Notify_FailingCallback_IsLoggedAndDroppedAndLaterOnesRun(bool synchronously)
    {
        await using var harness = new ExecutionHarness();
        var exception = new InvalidDataException("reaped-callback-failure-marker");
        var calls = 0;
        harness.Callback.OnEnded = _ =>
        {
            // More failures than may run at once: none may keep its place.
            if (Interlocked.Increment(ref calls) > 20)
            {
                return Task.CompletedTask;
            }

            return synchronously ? throw exception : Task.FromException(exception);
        };

        foreach (var task in Reaped.Many(TaskTerminalReason.Fenced, 25))
        {
            harness.Notifier.Notify(task, StorageIds.NewInstanceId());
        }

        await harness.WaitForAsync(() => harness.Callback.Contexts.Count == 25, "every callback");
        await harness.WaitForAsync(
            () => harness.Logs.Entries.Any(entry =>
                ReferenceEquals(entry.Exception, exception)
                || entry.Message.Contains(exception.Message, StringComparison.Ordinal)),
            "the failure to be logged");
        await harness.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(25, harness.Callback.Contexts.Count);
    }

    [Fact]
    [Trait("Req", "EXE-036")]
    public async Task Notify_WithoutARegisteredCallback_DoesNothing()
    {
        await using var harness = new ExecutionHarness(withCallback: false);

        harness.Notifier.Notify(Reaped.One(TaskTerminalReason.Ttl), StorageIds.NewInstanceId());
        await harness.SettleAsync();

        Assert.Empty(harness.Log.Of(Calls.OpenConnection, Calls.ReadEndedTask, Calls.TerminalCallback));
    }

    [Fact]
    [Trait("Req", "EXE-036")]
    [Trait("Req", "EXE-035")]
    public async Task DrainDeadline_ReapedCallbacksRunningAndQueued_WaitsForAllOfThem()
    {
        await using var harness = new ExecutionHarness();
        var blocked = harness.NewPendingTask();
        harness.Callback.OnEnded = _ => blocked.Task;
        foreach (var task in Reaped.Many(TaskTerminalReason.Ttl, 20))
        {
            harness.Notifier.Notify(task, StorageIds.NewInstanceId());
        }

        var drain = harness.DrainAsync(TestContext.Current.CancellationToken);
        await harness.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.False(drain.IsCompleted, "The drain did not wait for the callbacks.");

        blocked.SetResult();

        await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
        Assert.Equal(20, harness.Callback.Contexts.Count);
    }

    [Fact]
    [Trait("Req", "EXE-035")]
    public async Task DrainDeadline_CancelledWhileAReapedCallbackIsPending_StopsWaiting()
    {
        await using var harness = new ExecutionHarness();
        var blocked = harness.NewPendingTask();
        harness.Callback.OnEnded = _ => blocked.Task;
        harness.Notifier.Notify(Reaped.One(TaskTerminalReason.Ttl), StorageIds.NewInstanceId());
        using var deadline = new CancellationTokenSource();
        var drain = harness.DrainAsync(deadline.Token);
        await harness.SettleAsync();
        Assert.False(drain.IsCompleted);

        await deadline.CancelAsync();

        try
        {
            await drain.WaitAsync(ExecutionHarness.RealLimit, TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException) when (drain.IsCanceled)
        {
        }
    }
}
