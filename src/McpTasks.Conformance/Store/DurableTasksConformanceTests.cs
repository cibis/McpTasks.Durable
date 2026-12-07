using System.Diagnostics;
using System.Text.Json.Nodes;
using McpTasks.Conformance.Harness;
using Xunit;

#pragma warning disable CS1591 // The name of a test says what it requires.
#pragma warning disable CA1707 // Behaviour_Condition_Expected.

namespace McpTasks.Conformance;

/// <summary>
/// Tests that hold for McpTasks only: the queue, cancel, and the wire behaviour of the protocol
/// requirements (CNF-002), and the cross-instance guarantees (CNF-003).
/// </summary>
/// <typeparam name="TFixture">The consumer's fixture.</typeparam>
public abstract partial class DurableTasksConformanceTests<TFixture> : ConformanceTests<TFixture>
    where TFixture : DurableTasksFixture
{
    private const string TaskIdForm = "^[0-9a-f]{32}$";

    private static readonly string[] AcknowledgementFields = ["resultType", "_meta"];

    /// <summary>Creates the test class instance for one test.</summary>
    /// <param name="fixture">The consumer's fixture.</param>
    protected DurableTasksConformanceTests(TFixture fixture)
        : base(fixture)
    {
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-001")]
    [Trait("Req", "PRO-002")]
    [Trait("Req", "PRO-023")]
    [Trait("Req", "STO-025")]
    public async Task ToolCall_WithNoFreeSlot_RepliesWithTheStoredQueuedTask()
    {
        var ttl = TimeSpan.FromMinutes(7);
        var client = (await StartAsync(taskTtl: ttl, maxConcurrentTasks: 1)).Connect(Caller.Alice);
        await OccupySlotAsync(client);
        var key = NewKey();

        var created = await client.CreateTaskAsync(ConformanceTools.Echo, key);
        var queued = await client.ReadAsync(created.TaskId);

        Assert.Matches(TaskIdForm, created.TaskId);
        Assert.Equal(TaskView.Working, created.Status);
        Assert.Equal("Queued", created.StatusMessage);
        Assert.Equal(created.CreatedAt, created.LastUpdatedAt);
        Assert.Equal((long)ttl.TotalMilliseconds, created.TtlMs);
        Assert.True(created.PollIntervalMs > 0, created.ToString());
        Assert.Equal(TaskView.Working, queued.Status);
        Assert.Equal("Queued", queued.StatusMessage);
        Assert.Equal(created.CreatedAt, queued.CreatedAt);
        Assert.Equal(created.CreatedAt, queued.LastUpdatedAt);
        Assert.Equal(created.TtlMs, queued.TtlMs);
        Assert.True(queued.PollIntervalMs > 0, queued.ToString());
        Assert.Empty(Probe.Runs(key));
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-010")]
    [Trait("Req", "PRO-023")]
    [Trait("Req", "PRO-055")]
    [Trait("Req", "STO-025")]
    public async Task Task_FromRunningToFinished_ReportsItsTimesMessageAndPollInterval()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Progress, key);
        await Probe.StartedAsync(key);

        var running = await client.WaitForAsync(
            created.TaskId, task => task.StatusMessage == $"progress:{key}", "the progress message is reported");
        var again = await client.ReadAsync(created.TaskId);
        Probe.Release(key);
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal(TaskView.Working, running.Status);
        Assert.Equal(created.CreatedAt, running.CreatedAt);
        Assert.True(running.LastUpdatedAt >= running.CreatedAt, running.ToString());
        Assert.Equal(running.LastUpdatedAt, again.LastUpdatedAt);
        Assert.True(running.PollIntervalMs > 0, running.ToString());
        Assert.Equal(created.CreatedAt, completed.CreatedAt);
        Assert.True(completed.LastUpdatedAt >= running.LastUpdatedAt, completed.ToString());
        Assert.Equal(created.TtlMs, completed.TtlMs);
        Assert.Null(completed.PollIntervalMs);
        Assert.Equal($"released:{key}", completed.ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-030")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "PRO-041")]
    public async Task UpdateAndCancel_OfAReadableTask_ReplyWithAnEmptyAcknowledgement()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);

        AssertEmptyAcknowledgement(await client.UpdateAsync(created.TaskId, (MissingTaskId(), "unknown")));
        AssertEmptyAcknowledgement(await client.UpdateAsync(created.TaskId, (input, "value")));
        await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        AssertEmptyAcknowledgement(await client.UpdateAsync(created.TaskId, (input, "late")));
        AssertEmptyAcknowledgement(await client.CancelAsync(created.TaskId));

        var other = await client.CreateTaskAsync(ConformanceTools.Block, NewKey());
        AssertEmptyAcknowledgement(await client.CancelAsync(other.TaskId));
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "STO-012")]
    public async Task Cancel_QueuedTask_EndsAtOnceAndTheToolNeverRuns()
    {
        var client = (await StartAsync(maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var blocker = await OccupySlotAsync(client);
        var key = NewKey();
        var queued = await client.CreateTaskAsync(ConformanceTools.Echo, key);

        (await client.CancelAsync(queued.TaskId)).RequireResult();
        var cancelled = await client.ReadAsync(queued.TaskId);
        Probe.Release(blocker);
        // Claims are in queue order, so this task runs only after the cancelled one would have.
        var later = await client.CreateTaskAsync(ConformanceTools.Echo, NewKey());
        await client.WaitForStatusAsync(later.TaskId, TaskView.Completed);

        Assert.Equal(TaskView.Cancelled, cancelled.Status);
        Assert.Null(cancelled.PollIntervalMs);
        Assert.Empty(Probe.Runs(key));
        Assert.Equal(TaskView.Cancelled, (await client.ReadAsync(queued.TaskId)).Status);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "PRO-053")]
    public async Task Cancel_RunningTask_EndsAtOnceAndStopsTheTool()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Block, key);
        var run = await Probe.StartedAsync(key);

        (await client.CancelAsync(created.TaskId)).RequireResult();
        var cancelled = await client.ReadAsync(created.TaskId);

        Assert.Equal(TaskView.Cancelled, cancelled.Status);
        await Eventually.TrueAsync(() => run.Cancelled && run.Exited, "the tool is stopped");
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "STO-011")]
    public async Task Cancel_ToolThatIgnoresItsToken_DoesNotWaitForTheTool()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Stubborn, key);
        var run = await Probe.StartedAsync(key);

        (await client.CancelAsync(created.TaskId)).RequireResult();
        var cancelled = await client.ReadAsync(created.TaskId);

        Assert.Equal(TaskView.Cancelled, cancelled.Status);
        Assert.False(run.Exited, run.ToString());
        await Eventually.TrueAsync(() => run.Cancelled, "the tool's token is cancelled");
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-040")]
    [Trait("Req", "PRO-054")]
    [Trait("Req", "EXE-025")]
    public async Task Cancel_TaskWaitingForInput_EndsAtOnceAndAnswersTheToolWithCancel()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        // Without the token, only the server can end the tool's wait.
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key, new JsonObject { ["passToken"] = false });
        await client.WaitForInputAsync(created.TaskId);
        var run = await Probe.StartedAsync(key);

        (await client.CancelAsync(created.TaskId)).RequireResult();
        var cancelled = await client.ReadAsync(created.TaskId);

        Assert.Equal(TaskView.Cancelled, cancelled.Status);
        await Eventually.TrueAsync(() => run.Exited, "the tool's wait ends");
        Assert.Equal(["cancel"], run.Answers);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    public async Task UnknownTask_MissingForeignOrOfAnotherForm_IsTheNotFoundError()
    {
        var server = await StartAsync();
        var client = server.Connect(Caller.Alice);
        var foreign = await server.Connect(Caller.Bob).CreateTaskAsync(ConformanceTools.Block, NewKey());
        var own = await client.CreateTaskAsync(ConformanceTools.Block, NewKey());
        string[] unknown =
        [
            MissingTaskId(),
            foreign.TaskId,
            // The caller's own task, written in other forms.
            own.TaskId.ToUpperInvariant(),
            Guid.ParseExact(own.TaskId, "N").ToString("D"),
            own.TaskId[..31],
            "not-a-task",
        ];

        foreach (var taskId in unknown)
        {
            await AssertNotFoundAsync(client, taskId);
        }

        Assert.Equal(TaskView.Working, (await client.ReadAsync(own.TaskId)).Status);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    public async Task ExpiredTask_GetUpdateAndCancel_IsTheNotFoundError()
    {
        var client = (await StartAsync(taskTtl: TimeSpan.FromSeconds(4))).Connect(Caller.Alice);
        var created = await client.CreateTaskAsync(ConformanceTools.Echo, NewKey());
        await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        await Eventually.GetAsync(
            () => client.GetAsync(created.TaskId), reply => reply.Error is not null, "the expired task is not found");

        await AssertNotFoundAsync(client, created.TaskId);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "STO-013")]
    [Trait("Req", "STO-025")]
    [Trait("Req", "PRO-021")]
    [Trait("Req", "PRO-026")]
    [Trait("Req", "PRO-027")]
    [Trait("Req", "PRO-032")]
    [Trait("Req", "PRO-041")]
    [Trait("Req", "CTL-021")]
    [Trait("Req", "STO-051")]
    public async Task RunningTask_TtlElapsed_IsReadAsFailedForOneMoreTtlAndThenNotFound()
    {
        var ttl = TimeSpan.FromSeconds(5);
        var client = (await StartAsync(taskTtl: ttl)).Connect(Caller.Alice);
        var key = NewKey();
        var sinceBeforeCreation = Stopwatch.StartNew();
        var created = await client.CreateTaskAsync(ConformanceTools.Block, key);
        var run = await Probe.StartedAsync(key);

        // Every read until the move is a result: the task is not "not found" before it is reported failed.
        var failed = await client.WaitForAsync(
            created.TaskId, task => task.Status != TaskView.Working, "the expired task is moved");
        var update = await client.UpdateAsync(created.TaskId, (MissingTaskId(), "late"));
        var cancel = await client.CancelAsync(created.TaskId);
        var again = await client.ReadAsync(created.TaskId);

        Assert.Equal(TaskView.Failed, failed.Status);
        Assert.Null(failed.Result);
        AssertBuiltError(failed, "ttl");
        Assert.Equal("The task passed its time to live.", failed.StatusMessage);
        Assert.Equal(failed.StatusMessage, again.StatusMessage);
        Assert.Null(failed.PollIntervalMs);
        Assert.Equal((long)ttl.TotalMilliseconds, created.TtlMs);
        // The age at the move, which is at least the TTL, plus one more TTL.
        Assert.True(failed.TtlMs >= 2 * created.TtlMs, $"Created: {created}. Failed: {failed}");
        AssertEmptyAcknowledgement(update);
        AssertEmptyAcknowledgement(cancel);
        Assert.Equal(TaskView.Failed, again.Status);
        Assert.Equal(failed.TtlMs, again.TtlMs);
        Assert.True(JsonNode.DeepEquals(failed.Error, again.Error), $"The error changed: {failed} then {again}");
        await Eventually.TrueAsync(() => run.Cancelled && run.Exited, "the tool is stopped");

        await Eventually.GetAsync(
            () => client.GetAsync(created.TaskId), reply => reply.Error is not null, "the failed task is not found");

        // The task was created after the watch started, so neither TTL can have ended before it says so.
        Assert.True(
            sinceBeforeCreation.Elapsed >= (2 * ttl) - TimeSpan.FromMilliseconds(500),
            $"Not found after {sinceBeforeCreation.Elapsed}, before two TTLs of {ttl}.");
        await AssertNotFoundAsync(client, created.TaskId);
    }

    [Theory]
    [InlineData(false, McpConnection.Revision)]
    [InlineData(true, "2025-11-25")]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-012")]
    public async Task ToolCall_WithoutTheTasksExtension_IsRefusedAndCreatesNothing(bool declareTasks, string revision)
    {
        var client = (await StartAsync(maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var key = NewKey();

        var reply = await client.CallToolAsync(
            ConformanceTools.Echo, key, declareTasks: declareTasks, revision: revision);

        var error = reply.RequireError();
        Assert.Equal(-32021, error.Code);
        Assert.Contains(
            McpConnection.TasksExtension,
            error.Data?["requiredCapabilities"]?.ToJsonString() ?? string.Empty,
            StringComparison.Ordinal);
        await AssertNeverRanAsync(client, key);
    }

    // The wire contract gives this error the HTTP status 400 under revision 2026-07-28 or later only;
    // under an older revision the status is not part of the contract.
    [Theory]
    [InlineData(false, McpConnection.Revision)]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-012")]
    public async Task ToolCall_WithoutTheTasksExtension_HasHttpStatus400(bool declareTasks, string revision)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var reply = await client.CallToolAsync(
            ConformanceTools.Echo, NewKey(), declareTasks: declareTasks, revision: revision);

        Assert.Equal(-32021, reply.RequireError().Code);
        Assert.Equal(400, reply.HttpStatus);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-013")]
    public async Task ToolCall_UnknownTool_IsInvalidParams()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var reply = await client.CallToolAsync("conformance_no_such_tool", NewKey());

        Assert.Equal(-32602, reply.RequireError().Code);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-015")]
    [Trait("Req", "HST-030")]
    public async Task OwnerResolver_ThrowsAProtocolError_ReachesTheClientUnchangedAndNothingHappens()
    {
        var (owner, refused, taskId, run) = await StartWithRunningTaskAsync(ResolverFaults.ProtocolErrorSubject);
        var key = NewKey();

        McpReply[] replies =
        [
            await refused.CallToolAsync(ConformanceTools.Echo, key),
            await refused.GetAsync(taskId),
            await refused.UpdateAsync(taskId, (MissingTaskId(), "value")),
            await refused.CancelAsync(taskId),
        ];

        Assert.All(replies, reply =>
        {
            var error = reply.RequireError();
            Assert.Equal((int)ResolverFaults.ProtocolErrorCode, error.Code);
            Assert.Equal(ResolverFaults.ProtocolErrorMessage, error.Message);
        });
        Assert.Equal(TaskView.Working, (await owner.ReadAsync(taskId)).Status);
        Assert.False(run.Cancelled, run.ToString());
        await AssertNeverRanAsync(owner, key);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-015")]
    public async Task OwnerResolver_Fails_IsAnInternalErrorWithoutDetailsAndNothingHappens()
    {
        var (owner, failing, taskId, run) = await StartWithRunningTaskAsync(ResolverFaults.FailureSubject);
        var key = NewKey();

        McpReply[] replies =
        [
            await failing.CallToolAsync(ConformanceTools.Echo, key),
            await failing.GetAsync(taskId),
            await failing.UpdateAsync(taskId, (MissingTaskId(), "value")),
            await failing.CancelAsync(taskId),
        ];

        Assert.All(replies, reply =>
        {
            var error = reply.RequireError();
            Assert.Equal(-32603, error.Code);
            Assert.Null(error.Data?["retryAfterSeconds"]);
            Assert.DoesNotContain(ResolverFaults.FailureDetail, reply.Raw, StringComparison.Ordinal);
        });
        Assert.All(
            replies,
            reply => Assert.DoesNotContain(nameof(InvalidOperationException), reply.Raw, StringComparison.Ordinal));
        Assert.Equal(TaskView.Working, (await owner.ReadAsync(taskId)).Status);
        Assert.False(run.Cancelled, run.ToString());
        await AssertNeverRanAsync(owner, key);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-024")]
    [Trait("Req", "PRO-030")]
    public async Task InputRequired_TwoRequests_ListsTheOutstandingOnesByKey()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.AskTwice, key);

        var both = await client.WaitForInputAsync(created.TaskId, requests: 2);
        var first = both.InputKey($"{key}/first");
        var second = both.InputKey($"{key}/second");
        (await client.UpdateAsync(created.TaskId, (first, "one"))).RequireResult();
        var one = await client.ReadAsync(created.TaskId);
        (await client.UpdateAsync(created.TaskId, (second, "two"))).RequireResult();
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Matches(TaskIdForm, first);
        Assert.Matches(TaskIdForm, second);
        Assert.NotEqual(first, second);
        Assert.All(
            both.InputRequests!,
            request => Assert.Equal("elicitation/create", (string?)request.Value?["method"]));
        Assert.True(both.PollIntervalMs > 0, both.ToString());
        Assert.Equal(TaskView.InputRequired, one.Status);
        Assert.Equal([second], one.InputRequests!.Select(request => request.Key));
        Assert.Equal("answers:one,two", completed.ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-024")]
    [Trait("Req", "EXE-021")]
    public async Task InputRequired_AnsweredWhileNoSlotIsFree_ReportsResumingUntilOneIs()
    {
        var client = (await StartAsync(maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);
        // A held wait frees its slot, which this task takes.
        var blocker = await OccupySlotAsync(client);

        (await client.UpdateAsync(created.TaskId, (input, "value"))).RequireResult();
        var resuming = await client.WaitForAsync(
            created.TaskId,
            task => task.StatusMessage == "Answer received, resuming shortly",
            "the answered task waits for a slot");

        Assert.Equal(TaskView.InputRequired, resuming.Status);
        Assert.NotNull(resuming.InputRequests);
        Assert.Empty(resuming.InputRequests);
        Assert.Empty(Assert.Single(Probe.Runs(key)).Answers);

        Probe.Release(blocker);
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        Assert.Equal("answer:value", completed.ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-026")]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "STO-051")]
    public async Task FailedTask_WithoutAStoredResult_CarriesABuiltError()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        // An error object over the result limit is dropped, so the task has no stored result.
        var created = await client.CreateTaskAsync(ConformanceTools.LargeProtocolError, NewKey());
        var failed = await client.WaitForAsync(created.TaskId, task => task.Ended, "the task has ended");

        Assert.Equal(TaskView.Failed, failed.Status);
        Assert.Null(failed.Result);
        AssertBuiltError(failed, "tool_error");
        Assert.DoesNotContain(new string(ConformanceTools.LargeFiller, 32), failed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-023")]
    [Trait("Req", "PRO-026")]
    [Trait("Req", "STO-051")]
    public async Task FailedTask_WithTheRunsOwnError_HasAStatusMessage()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var created = await client.CreateTaskAsync(ConformanceTools.ProtocolError, NewKey());
        var failed = await client.WaitForAsync(created.TaskId, task => task.Ended, "the task has ended");

        Assert.Equal(TaskView.Failed, failed.Status);
        // It may differ from the message of the run's own error.
        Assert.False(string.IsNullOrWhiteSpace(failed.StatusMessage), failed.ToString());
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "EXE-032")]
    [Trait("Req", "PRO-025")]
    public async Task ToolResult_OverTheResultLimit_CompletesWithAToolErrorThatNamesTheLimit()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var created = await client.CreateTaskAsync(ConformanceTools.Large, NewKey());
        var ended = await client.WaitForAsync(created.TaskId, task => task.Ended, "the task has ended");

        Assert.Equal(TaskView.Completed, ended.Status);
        Assert.Null(ended.Error);
        Assert.Null(ended.StatusMessage);
        Assert.True((bool?)ended.Result?["isError"], ended.ToString());
        var content = Assert.Single(ended.Result!["content"]!.AsArray());
        Assert.Equal("text", (string?)content!["type"]);
        // The default of MaxResultBytes, which is also the ceiling.
        Assert.Contains("1048576", ended.ResultText, StringComparison.Ordinal);
        Assert.Contains("link", ended.ResultText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(new string(ConformanceTools.LargeFiller, 32), ended.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-054")]
    [Trait("Req", "PRO-058")]
    public async Task InputRequest_FromAClientWithoutElicitation_IsNeverAskedAndTheToolFails()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();

        // The later reads declare elicitation, which does not count for the task.
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key, declareElicitation: false);
        var ended = await client.WaitForAsync(
            created.TaskId,
            task =>
            {
                Assert.NotEqual(TaskView.InputRequired, task.Status);
                return task.Ended;
            },
            "the task has ended");

        Assert.Equal(TaskView.Completed, ended.Status);
        Assert.True((bool?)ended.Result?["isError"], ended.ToString());
        Assert.Empty(Assert.Single(Probe.Runs(key)).Answers);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-060")]
    public async Task Request_WithAnOriginThatIsNotAllowed_Is403AndRunsNothing()
    {
        var server = await StartAsync();
        var client = server.Connect(Caller.Alice);
        var browser = server.Connect(Caller.Alice, "https://unknown.conformance.test");
        var running = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Block, running);
        var run = await Probe.StartedAsync(running);
        var key = NewKey();

        McpReply[] replies =
        [
            await browser.CallToolAsync(ConformanceTools.Echo, key),
            await browser.GetAsync(created.TaskId),
            await browser.UpdateAsync(created.TaskId, (MissingTaskId(), "value")),
            await browser.CancelAsync(created.TaskId),
        ];

        Assert.All(replies, reply =>
        {
            Assert.Equal(403, reply.HttpStatus);
            Assert.Empty(reply.Raw);
        });
        Assert.Equal(TaskView.Working, (await client.ReadAsync(created.TaskId)).Status);
        Assert.False(run.Cancelled, run.ToString());
        await AssertNeverRanAsync(client, key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DurableTasksFixture.AllowedOrigin)]
    [InlineData("HTTPS://Allowed.Conformance.Test")]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-060")]
    [Trait("Req", "HST-039")]
    public async Task Request_WithoutAnOriginOrWithAnAllowedOne_IsServed(string? origin)
    {
        var client = (await StartAsync()).Connect(Caller.Alice, origin);
        var key = NewKey();

        var created = await client.CreateTaskAsync(ConformanceTools.Echo, key);
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal($"echo:{key}", completed.ResultText);
    }

    private static void AssertBuiltError(TaskView failed, string reason)
    {
        Assert.NotNull(failed.Error);
        Assert.Equal(-32603, (int?)failed.Error["code"]);
        Assert.Equal(reason, (string?)failed.Error["data"]?["reason"]);
        Assert.False(string.IsNullOrWhiteSpace(failed.StatusMessage), failed.ToString());
        Assert.Equal(failed.StatusMessage, (string?)failed.Error["message"]);
    }

    private static void AssertEmptyAcknowledgement(McpReply reply)
    {
        var result = reply.RequireResult();
        Assert.Equal("complete", (string?)result["resultType"]);
        Assert.All(result.Select(field => field.Key), field => Assert.Contains(field, AcknowledgementFields));
    }

    private static async Task AssertNotFoundAsync(McpConnection client, string taskId)
    {
        McpReply[] replies =
        [
            await client.GetAsync(taskId),
            await client.UpdateAsync(taskId, (MissingTaskId(), "value")),
            await client.CancelAsync(taskId),
        ];

        Assert.All(replies, reply =>
        {
            var error = reply.RequireError();
            Assert.Equal(-32602, error.Code);
            Assert.Equal($"Unknown task: '{taskId}'", error.Message);
            Assert.Null(error.Data);
        });
    }

    /// <summary>Starts a tool that holds a running slot until its returned key is released.</summary>
    private async Task<string> OccupySlotAsync(McpConnection client)
    {
        var key = NewKey();
        await client.CreateTaskAsync(ConformanceTools.Block, key);
        await Probe.StartedAsync(key);
        return key;
    }

    // Requires that a refused call stored no task: claims are in queue order, so a stored task would
    // have been claimed before the one created and awaited here.
    private async Task AssertNeverRanAsync(McpConnection client, string key)
    {
        var later = await client.CreateTaskAsync(ConformanceTools.Echo, NewKey());
        await client.WaitForStatusAsync(later.TaskId, TaskView.Completed);
        Assert.Empty(Probe.Runs(key));
    }

    private async Task<(McpConnection Owner, McpConnection Faulty, string TaskId, ToolRun Run)> StartWithRunningTaskAsync(
        string faultySubject)
    {
        var server = await StartAsync();
        var owner = server.Connect(Caller.Alice);
        var key = NewKey();
        var created = await owner.CreateTaskAsync(ConformanceTools.Block, key);
        var run = await Probe.StartedAsync(key);
        return (owner, server.Connect(new Caller(Caller.Alice.Issuer, faultySubject)), created.TaskId, run);
    }
}
