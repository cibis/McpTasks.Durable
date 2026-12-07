using System.Diagnostics;
using System.Text.Json.Nodes;
using McpTasks.Conformance.Harness;
using Xunit;

#pragma warning disable CS1591 // The name of a test says what it requires.
#pragma warning disable CA1707 // Behaviour_Condition_Expected.

namespace McpTasks.Conformance;

/// <summary>Single-instance tests that hold for any <c>IMcpTaskStore</c> (CNF-002).</summary>
/// <typeparam name="TFixture">The consumer's fixture.</typeparam>
public abstract class TaskStoreConformanceTests<TFixture> : ConformanceTests<TFixture>
    where TFixture : McpTaskStoreFixture
{
    /// <summary>Creates the test class instance for one test.</summary>
    /// <param name="fixture">The consumer's fixture.</param>
    protected TaskStoreConformanceTests(TFixture fixture)
        : base(fixture)
    {
    }

    [Fact]
    [Trait("Req", "CNF-001")]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-001")]
    [Trait("Req", "PRO-023")]
    [Trait("Req", "PRO-025")]
    [Trait("Req", "STO-015")]
    public async Task ToolCall_Accepted_CreatesATaskThatIsReadUntilItsResult()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();

        var created = await client.CreateTaskAsync(ConformanceTools.Block, key);
        var running = await client.ReadAsync(created.TaskId);

        Assert.NotEmpty(created.TaskId);
        Assert.Equal(TaskView.Working, running.Status);
        Assert.Equal(created.CreatedAt, running.CreatedAt);
        Assert.Null(running.Result);

        await Probe.StartedAsync(key);
        Probe.Release(key);
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal($"released:{key}", completed.ResultText);
        Assert.Equal(created.CreatedAt, completed.CreatedAt);
        Assert.Single(Probe.Runs(key));
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-025")]
    public async Task ToolFailure_OrdinaryException_CompletesWithAnErrorResult()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var created = await client.CreateTaskAsync(ConformanceTools.Fail, NewKey());
        var ended = await client.WaitForAsync(created.TaskId, task => task.Ended, "the task has ended");

        Assert.Equal(TaskView.Completed, ended.Status);
        Assert.True((bool?)ended.Result?["isError"], ended.ToString());
        Assert.DoesNotContain(ConformanceTools.FailureDetail, ended.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-026")]
    public async Task ToolFailure_ProtocolError_FailsWithThatError()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var created = await client.CreateTaskAsync(ConformanceTools.ProtocolError, NewKey());
        var ended = await client.WaitForAsync(created.TaskId, task => task.Ended, "the task has ended");

        Assert.Equal(TaskView.Failed, ended.Status);
        Assert.NotNull(ended.Error);
        Assert.Equal((int)ConformanceTools.ProtocolErrorCode, (int?)ended.Error["code"]);
        Assert.Contains(ConformanceTools.ProtocolErrorMessage, (string?)ended.Error["message"], StringComparison.Ordinal);
        Assert.Null(ended.Result);
    }

    [Theory]
    [InlineData("https://issuer.conformance.test", "bob")]
    [InlineData("https://other-issuer.conformance.test", "alice")]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    [Trait("Req", "HST-030")]
    [Trait("Req", "STO-015")]
    public async Task RunningTask_OfAnotherOwner_FailsLikeAMissingTaskAndIsUntouched(string issuer, string subject)
    {
        var server = await StartAsync();
        var owner = server.Connect(Caller.Alice);
        var other = server.Connect(new Caller(issuer, subject));
        var key = NewKey();
        var created = await owner.CreateTaskAsync(ConformanceTools.Block, key);
        var run = await Probe.StartedAsync(key);

        await AssertLikeMissingAsync(other, created.TaskId, MissingTaskId());

        Assert.Equal(TaskView.Working, (await owner.ReadAsync(created.TaskId)).Status);
        Assert.False(run.Cancelled, run.ToString());
        Probe.Release(key);
        await owner.WaitForStatusAsync(created.TaskId, TaskView.Completed);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    [Trait("Req", "PRO-030")]
    [Trait("Req", "HST-030")]
    public async Task WaitingTask_AnsweredByAnotherOwner_FailsLikeAMissingTaskAndDeliversNothing()
    {
        var server = await StartAsync();
        var owner = server.Connect(Caller.Alice);
        var other = server.Connect(Caller.Bob);
        var key = NewKey();
        var created = await owner.CreateTaskAsync(ConformanceTools.Ask, key);
        var waiting = await owner.WaitForInputAsync(created.TaskId);

        await AssertLikeMissingAsync(other, created.TaskId, waiting.InputKey(key));

        (await owner.UpdateAsync(created.TaskId, (waiting.InputKey(key), "owner"))).RequireResult();
        var completed = await owner.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        Assert.Equal("answer:owner", completed.ResultText);
        Assert.Equal(["owner"], Assert.Single(Probe.Runs(key)).Answers);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    [Trait("Req", "HST-030")]
    [Trait("Req", "STO-015")]
    public async Task FinishedTask_OfAnotherOwner_FailsLikeAMissingTask()
    {
        var server = await StartAsync();
        var owner = server.Connect(Caller.Alice);
        var other = server.Connect(Caller.Bob);
        var key = NewKey();
        var created = await owner.CreateTaskAsync(ConformanceTools.Echo, key);
        await owner.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        await AssertLikeMissingAsync(other, created.TaskId, MissingTaskId());
        // Once more after the owner's own read, which a cache of finished tasks serves.
        Assert.Equal($"echo:{key}", (await owner.ReadAsync(created.TaskId)).ResultText);
        await AssertLikeMissingAsync(other, created.TaskId, MissingTaskId());
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    [Trait("Req", "STO-015")]
    public async Task FinishedTask_TtlElapsed_IsNotFound()
    {
        var ttl = TimeSpan.FromSeconds(5);
        var client = (await StartAsync(taskTtl: ttl)).Connect(Caller.Alice);
        var sinceBeforeCreation = Stopwatch.StartNew();
        var created = await client.CreateTaskAsync(ConformanceTools.Echo, NewKey());
        await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        await Eventually.GetAsync(
            () => client.GetAsync(created.TaskId), reply => reply.Error is not null, "the expired task is not found");

        // The task was created after the watch started, so it cannot expire before the TTL on it.
        Assert.True(
            sinceBeforeCreation.Elapsed >= ttl - TimeSpan.FromMilliseconds(500),
            $"Not found after {sinceBeforeCreation.Elapsed}, before the TTL of {ttl}.");
        await AssertLikeMissingAsync(client, created.TaskId, MissingTaskId());
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    public async Task RunningTask_TtlElapsed_IsNotFound()
    {
        var client = (await StartAsync(taskTtl: TimeSpan.FromSeconds(5))).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Block, key);
        await Probe.StartedAsync(key);

        // A store may keep the task readable for a while after its TTL, for example as ended; only that it
        // is not found in the end is required here.
        await Eventually.GetAsync(
            () => client.GetAsync(created.TaskId), reply => reply.Error is not null, "the expired task is not found");

        await AssertLikeMissingAsync(client, created.TaskId, MissingTaskId());
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "STO-010")]
    public async Task Cancel_RunningTask_IsAcknowledgedAndEndsCancelled()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Block, key);
        await Probe.StartedAsync(key);

        (await client.CancelAsync(created.TaskId)).RequireResult();

        var cancelled = await client.WaitForStatusAsync(created.TaskId, TaskView.Cancelled);
        Assert.Null(cancelled.Result);
        Assert.Null(cancelled.Error);
    }

    [Theory]
    [InlineData(ConformanceTools.Echo, TaskView.Completed)]
    [InlineData(ConformanceTools.Fail, TaskView.Completed)]
    [InlineData(ConformanceTools.ProtocolError, TaskView.Failed)]
    [InlineData(ConformanceTools.Block, TaskView.Cancelled)]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-032")]
    [Trait("Req", "PRO-041")]
    [Trait("Req", "STO-011")]
    public async Task EndedTask_CancelledAndAnswered_IsAcknowledgedAndNeverChanges(string tool, string status)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(tool, key);
        if (status == TaskView.Cancelled)
        {
            await Probe.StartedAsync(key);
            (await client.CancelAsync(created.TaskId)).RequireResult();
        }

        var ended = await client.WaitForStatusAsync(created.TaskId, status);

        (await client.CancelAsync(created.TaskId)).RequireResult();
        (await client.UpdateAsync(created.TaskId, (MissingTaskId(), "late"))).RequireResult();
        (await client.CancelAsync(created.TaskId)).RequireResult();

        AssertUnchanged(ended, await client.ReadAsync(created.TaskId));
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "STO-011")]
    public async Task CancelledTask_ToolReturnsAfterwards_StaysCancelled()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Stubborn, key);
        var run = await Probe.StartedAsync(key);
        (await client.CancelAsync(created.TaskId)).RequireResult();
        var cancelled = await client.WaitForStatusAsync(created.TaskId, TaskView.Cancelled);

        Probe.Release(key);
        await Eventually.TrueAsync(() => run.Exited, "the cancelled tool has returned");
        // A later task gives the late result time to arrive.
        var later = await client.CreateTaskAsync(ConformanceTools.Echo, NewKey());
        await client.WaitForStatusAsync(later.TaskId, TaskView.Completed);

        AssertUnchanged(cancelled, await client.ReadAsync(created.TaskId));
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-023")]
    [Trait("Req", "PRO-024")]
    [Trait("Req", "PRO-030")]
    [Trait("Req", "PRO-031")]
    [Trait("Req", "PRO-032")]
    [Trait("Req", "EXE-022")]
    public async Task Answers_RepeatedAndDifferent_OnlyTheFirstReachesTheToolOnce()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key, new JsonObject { ["hold"] = true });
        var waiting = await client.WaitForInputAsync(created.TaskId);
        var input = waiting.InputKey(key);
        Assert.Equal("elicitation/create", (string?)waiting.InputRequests![input]!["method"]);

        (await client.UpdateAsync(created.TaskId, (input, "first"))).RequireResult();
        (await client.UpdateAsync(created.TaskId, (input, "first"))).RequireResult();
        (await client.UpdateAsync(created.TaskId, (input, "second"))).RequireResult();
        var run = await Probe.StartedAsync(key);
        await Eventually.TrueAsync(() => run.Answers.Count > 0, "the answer reaches the tool");
        // The same again once the tool has its answer and is still running.
        (await client.UpdateAsync(created.TaskId, (input, "first"))).RequireResult();
        (await client.UpdateAsync(created.TaskId, (input, "third"))).RequireResult();
        var resumed = await client.WaitForStatusAsync(created.TaskId, TaskView.Working);
        Assert.Null(resumed.InputRequests);
        Probe.Release(key);
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal("answer:first", completed.ResultText);
        Assert.Equal(["first"], Assert.Single(Probe.Runs(key)).Answers);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-030")]
    [Trait("Req", "EXE-022")]
    public async Task Answers_SentAtTheSameTime_ExactlyOneReachesTheTool()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);
        var values = Enumerable.Range(0, 8).Select(number => $"answer-{number}").ToArray();

        var replies = await Task.WhenAll(values.Select(value => client.UpdateAsync(created.TaskId, (input, value))));
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.All(replies, reply => reply.RequireResult());
        var received = Assert.Single(Assert.Single(Probe.Runs(key)).Answers);
        Assert.Contains(received, values);
        Assert.Equal($"answer:{received}", completed.ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-032")]
    public async Task Answers_WithAnUnknownKey_IgnoresItAndDeliversTheOthers()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);

        (await client.UpdateAsync(created.TaskId, (MissingTaskId(), "unknown"), (input, "known"))).RequireResult();
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal("answer:known", completed.ResultText);
        Assert.Equal(["known"], Assert.Single(Probe.Runs(key)).Answers);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-022")]
    [Trait("Req", "STO-010")]
    [Trait("Req", "STO-014")]
    [Trait("Req", "STO-015")]
    public async Task Get_WhileTheTaskEnds_IsNeverNotFound()
    {
        var server = await StartAsync();

        for (var round = 0; round < 30; round++)
        {
            // One owner per round, so that the polling stays within the rate limit of each.
            var client = server.Connect(new Caller(Caller.Alice.Issuer, $"poller-{round}"));
            var key = NewKey();
            var created = await client.CreateTaskAsync(ConformanceTools.Block, key);
            await Probe.StartedAsync(key);

            var polling = Enumerable.Range(0, 3)
                .Select(_ => Eventually.GetAsync(
                    () => client.ReadAsync(created.TaskId), task => task.Ended, "the polled task ends"))
                .ToArray();
            // Every second round ends the task by cancel instead of by its result.
            var cancel = round % 2 == 1;
            if (cancel)
            {
                (await client.CancelAsync(created.TaskId)).RequireResult();
            }
            else
            {
                Probe.Release(key);
            }

            var seen = await Task.WhenAll(polling);

            var expected = cancel ? TaskView.Cancelled : TaskView.Completed;
            Assert.All(seen, task => Assert.Equal(expected, task.Status));
        }
    }

    // pollIntervalMs and result metadata are not part of what a task is.
    private static void AssertUnchanged(TaskView before, TaskView after)
    {
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.StatusMessage, after.StatusMessage);
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(before.LastUpdatedAt, after.LastUpdatedAt);
        Assert.Equal(before.TtlMs, after.TtlMs);
        Assert.True(JsonNode.DeepEquals(before.Result, after.Result), $"The result changed: {before} then {after}");
        Assert.True(JsonNode.DeepEquals(before.Error, after.Error), $"The error changed: {before} then {after}");
    }
}
