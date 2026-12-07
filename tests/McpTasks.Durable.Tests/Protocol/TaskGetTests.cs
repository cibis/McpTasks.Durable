using System.Globalization;
using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Protocol;

public sealed class TaskGetTests
{
    private static DateTimeOffset Time(JsonNode node) =>
        DateTimeOffset.Parse(node.GetValue<string>(), CultureInfo.InvariantCulture);

    private static async Task<JsonObject> ReadAsync(ProtocolHarness harness, Guid taskId) =>
        (await harness.GetAsync(taskId)).Success;

    private static void AssertJson(string expected, JsonNode? actual) => Assert.True(
        JsonNode.DeepEquals(JsonNode.Parse(expected), actual),
        $"Expected {expected}, got {actual?.ToJsonString()}.");

    // The queued interval is tested in QueuedPollIntervalTests.

    [Theory]
    [Trait("Req", "PRO-010")]
    [InlineData(0.0, 1_000)]
    [InlineData(9.999, 1_000)]
    [InlineData(10.0, 2_000)]
    [InlineData(60.0, 2_000)]
    [InlineData(60.001, 5_000)]
    [InlineData(3600.0, 5_000)]
    public async Task PollInterval_RunningTask_FollowsTheRunningTime(double seconds, long milliseconds)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.Put(
            harness, taskId, ActiveTaskStatus.Working, runningTime: TimeSpan.FromSeconds(seconds));

        var task = await ReadAsync(harness, taskId);

        Assert.Equal(milliseconds, task["pollIntervalMs"]!.GetValue<long>());
    }

    [Fact]
    [Trait("Req", "PRO-010")]
    public async Task PollInterval_WaitingForInput_IsTheWaitingInterval()
    {
        await using var harness = new ProtocolHarness(
            o => o.WaitingPollInterval = TimeSpan.FromSeconds(7));
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());

        var task = await ReadAsync(harness, taskId);

        Assert.Equal(7_000, task["pollIntervalMs"]!.GetValue<long>());
    }

    [Theory]
    [Trait("Req", "PRO-010")]
    [InlineData(TaskTerminalStatus.Completed)]
    [InlineData(TaskTerminalStatus.Failed)]
    [InlineData(TaskTerminalStatus.Cancelled)]
    public async Task PollInterval_FinishedTask_IsOmitted(object status)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var terminal = (TaskTerminalStatus)status;
        Snapshots.PutFinished(
            harness,
            taskId,
            terminal,
            terminal == TaskTerminalStatus.Failed ? TaskTerminalReason.ToolError : TaskTerminalReason.None,
            result: terminal == TaskTerminalStatus.Completed ? """{"content":[]}""" : null);

        var task = await ReadAsync(harness, taskId);

        Assert.Null(task["pollIntervalMs"]);
    }

    [Fact]
    [Trait("Req", "PRO-011")]
    public async Task RateLimit_BeyondTheBurst_RefusesWithoutReading()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        for (var i = 0; i < 20; i++)
        {
            _ = (await harness.GetAsync(taskId)).Success;
        }

        var reads = harness.Log.Count(Calls.ReaderGet);
        var refused = await harness.GetAsync(taskId);

        Assert.Equal(-32603, refused.Code);
        Assert.Equal("rate_limited", refused.Data!["reason"]!.GetValue<string>());
        Assert.Equal(1, refused.Data!["retryAfterSeconds"]!.GetValue<int>());
        Assert.Equal(reads, harness.Log.Count(Calls.ReaderGet));
        Assert.Equal(0, harness.Log.Count(Calls.Read));
        Assert.Equal(CallRejectionReason.RateLimited, Assert.Single(harness.Metrics.Rejections));
    }

    [Fact]
    [Trait("Req", "PRO-011")]
    public async Task RateLimit_AsTimePasses_RefillsAtTheRate()
    {
        await using var harness = new ProtocolHarness(o =>
        {
            o.GetRateLimitBurst = 2;
            o.GetRateLimitPerSecond = 5;
        });
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        _ = (await harness.GetAsync(taskId)).Success;
        _ = (await harness.GetAsync(taskId)).Success;
        _ = (await harness.GetAsync(taskId)).Failure;

        harness.Time.Advance(TimeSpan.FromMilliseconds(100));
        var tooEarly = await harness.GetAsync(taskId);
        harness.Time.Advance(TimeSpan.FromMilliseconds(101));
        var refilled = await harness.GetAsync(taskId);
        var again = await harness.GetAsync(taskId);

        _ = tooEarly.Failure;
        _ = refilled.Success;
        _ = again.Failure;
    }

    [Fact]
    [Trait("Req", "PRO-011")]
    public async Task RateLimit_OneOwnerExhausted_DoesNotLimitAnother()
    {
        await using var harness = new ProtocolHarness(o => o.GetRateLimitBurst = 1);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        _ = (await harness.GetAsync(taskId)).Success;
        _ = (await harness.GetAsync(taskId)).Failure;

        harness.Owners.OnResolve = _ => new McpTaskOwner(FakeOwnerResolver.Default.Issuer, "bob");
        var other = await harness.GetAsync(taskId);

        // Bob does not own the task: he is told so, not that he is too fast.
        Assert.Equal(-32602, other.Code);
    }

    [Fact]
    [Trait("Req", "PRO-020")]
    public async Task Get_Task_IsReadThroughTheReaderForTheResolvedOwner()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);

        _ = await ReadAsync(harness, taskId);

        var read = Assert.Single(harness.Log.Of(Calls.ReaderGet));
        Assert.Equal(taskId, read.Argument<Guid>(0));
        Assert.Equal(FakeOwnerResolver.Default.Issuer, read.Argument<string>(1));
        Assert.Equal(FakeOwnerResolver.Default.Subject, read.Argument<string>(2));
        Assert.Equal(0, harness.Log.Count(Calls.Read));
    }

    [Theory]
    [Trait("Req", "PRO-021")]
    [InlineData("tasks/get")]
    [InlineData("tasks/update")]
    [InlineData("tasks/cancel")]
    public async Task NotFound_UnknownOrForeignTask_IsTheSameError(string method)
    {
        await using var harness = new ProtocolHarness();
        var foreign = Guid.NewGuid();
        Snapshots.Put(harness, foreign, ActiveTaskStatus.Working);
        harness.Owners.OnResolve = _ => new McpTaskOwner(FakeOwnerResolver.Default.Issuer, "bob");
        var unknown = Guid.NewGuid();
        // The dialect knows no such task for this owner either.
        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.TaskNotActive;

        foreach (var taskId in new[] { foreign, unknown })
        {
            var id = taskId.ToString("N");
            var reply = await SendAsync(harness, method, id);

            Assert.Equal(-32602, reply.Code);
            Assert.Equal($"Unknown task: '{id}'", reply.Message);
            Assert.Null(reply.Failure["data"]);
        }

        Assert.Equal(0, harness.Log.Count(Calls.Move));
        Assert.Empty(harness.Registry.Cancelled);
        Assert.Equal(0, harness.Log.Count(Calls.TryDeliverAnswer));
    }

    [Theory]
    [Trait("Req", "PRO-021")]
    [InlineData("tasks/get", "nonsense")]
    [InlineData("tasks/get", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("tasks/get", "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("tasks/update", "nonsense")]
    [InlineData("tasks/update", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("tasks/cancel", "nonsense")]
    [InlineData("tasks/cancel", "01234567-89ab-cdef-0123-456789abcdef")]
    public async Task NotFound_IdOfAnotherForm_IsATaskThatDoesNotExist(string method, string id)
    {
        await using var harness = new ProtocolHarness();
        if (Guid.TryParse(id, out var parsed))
        {
            // The same 128 bits in the accepted form name a task that exists.
            Snapshots.Put(harness, parsed, ActiveTaskStatus.Working);
        }

        var reply = await SendAsync(harness, method, id);

        Assert.Equal(-32602, reply.Code);
        Assert.Equal($"Unknown task: '{id}'", reply.Message);
        Assert.Null(reply.Failure["data"]);
        Assert.Equal(0, harness.Log.Count(Calls.Move));
        Assert.Equal(0, harness.Log.Count(Calls.WriteAnswer));
    }

    private static Task<McpReply> SendAsync(ProtocolHarness harness, string method, string id) => method switch
    {
        "tasks/get" => harness.GetAsync(id),
        "tasks/update" => harness.UpdateAsync(
            id,
            new JsonObject { [Guid.NewGuid().ToString("N")] = new JsonObject { ["action"] = "accept" } }),
        _ => harness.CancelAsync(id),
    };

    [Theory]
    [Trait("Req", "PRO-023")]
    [InlineData(ActiveTaskStatus.Queued, null, "working", "Queued")]
    [InlineData(ActiveTaskStatus.Working, "Half done", "working", "Half done")]
    [InlineData(ActiveTaskStatus.Working, null, "working", null)]
    [InlineData(ActiveTaskStatus.InputRequired, "Need a name", "input_required", "Need a name")]
    [InlineData(ActiveTaskStatus.InputRequired, null, "input_required", null)]
    public async Task Get_ActiveTask_ReportsStatusAndFields(
        object status, string? stored, string reported, string? message)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, (ActiveTaskStatus)status, stored);

        var task = await ReadAsync(harness, taskId);

        Assert.Equal(taskId.ToString("N"), task["taskId"]!.GetValue<string>());
        Assert.Equal(reported, task["status"]!.GetValue<string>());
        Assert.Equal(message, task["statusMessage"]?.GetValue<string>());
        Assert.Equal(Snapshots.Created, Time(task["createdAt"]!));
        var updated = (ActiveTaskStatus)status == ActiveTaskStatus.Queued
            ? Snapshots.Created
            : Snapshots.Created.AddSeconds(3);
        Assert.Equal(updated, Time(task["lastUpdatedAt"]!));
        Assert.Equal((long)Snapshots.Ttl.TotalMilliseconds, task["ttlMs"]!.GetValue<long>());
    }

    [Theory]
    [Trait("Req", "PRO-023")]
    [InlineData(TaskTerminalStatus.Completed, "completed", null)]
    [InlineData(TaskTerminalStatus.Completed, "completed", "All done")]
    [InlineData(TaskTerminalStatus.Failed, "failed", "It broke")]
    [InlineData(TaskTerminalStatus.Cancelled, "cancelled", null)]
    [InlineData(TaskTerminalStatus.Cancelled, "cancelled", "Stopped")]
    public async Task Get_FinishedTask_ReportsStatusAndFields(object status, string reported, string? message)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var terminal = (TaskTerminalStatus)status;
        Snapshots.PutFinished(
            harness,
            taskId,
            terminal,
            terminal == TaskTerminalStatus.Failed ? TaskTerminalReason.ToolError : TaskTerminalReason.None,
            message,
            terminal == TaskTerminalStatus.Completed ? """{"content":[]}""" : null);

        var task = await ReadAsync(harness, taskId);

        Assert.Equal(taskId.ToString("N"), task["taskId"]!.GetValue<string>());
        Assert.Equal(reported, task["status"]!.GetValue<string>());
        Assert.Equal(message, task["statusMessage"]?.GetValue<string>());
        Assert.Equal(Snapshots.Created, Time(task["createdAt"]!));
        Assert.Equal(Snapshots.Created.AddSeconds(30), Time(task["lastUpdatedAt"]!));
        Assert.Equal((long)Snapshots.Ttl.TotalMilliseconds, task["ttlMs"]!.GetValue<long>());
    }

    [Fact]
    [Trait("Req", "PRO-024")]
    public async Task Get_InputRequiredTask_CarriesEveryOutstandingRequestByItsId()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, first, second);

        var task = await ReadAsync(harness, taskId);

        var requests = task["inputRequests"]!.AsObject();
        Assert.Equal(
            new[] { first.ToString("N"), second.ToString("N") }.Order(StringComparer.Ordinal),
            requests.Select(r => r.Key).Order(StringComparer.Ordinal));
        AssertJson(Snapshots.ElicitationRequest, requests[first.ToString("N")]);
    }

    [Fact]
    [Trait("Req", "PRO-024")]
    public async Task Get_InputRequiredTaskWithNothingOutstanding_CarriesAnEmptyMap()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId);

        var task = await ReadAsync(harness, taskId);

        Assert.Equal("input_required", task["status"]!.GetValue<string>());
        Assert.Empty(task["inputRequests"]!.AsObject());
    }

    [Theory]
    [Trait("Req", "PRO-025")]
    [InlineData("""{"content":[{"type":"text","text":"hi"}],"isError":false}""")]
    [InlineData("""{"content":[{"type":"text","text":"bad"}],"isError":true}""")]
    public async Task Get_CompletedTask_CarriesTheStoredResult(string stored)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutFinished(harness, taskId, TaskTerminalStatus.Completed, result: stored);

        var task = await ReadAsync(harness, taskId);

        Assert.Equal("completed", task["status"]!.GetValue<string>());
        AssertJson(stored, task["result"]);
        Assert.Null(task["error"]);
    }

    [Fact]
    [Trait("Req", "PRO-026")]
    public async Task Get_FailedTaskWithAStoredError_ReturnsItUnchanged()
    {
        const string stored = """{"code":-32001,"message":"No stock","data":{"sku":"A1"}}""";
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutFinished(
            harness, taskId, TaskTerminalStatus.Failed, TaskTerminalReason.ToolError, "something else", stored);

        var task = await ReadAsync(harness, taskId);

        AssertJson(stored, task["error"]);
        Assert.Null(task["result"]);
    }

    [Theory]
    [Trait("Req", "PRO-026")]
    [InlineData(TaskTerminalReason.ToolError, "tool_error")]
    [InlineData(TaskTerminalReason.InstanceDead, "instance_dead")]
    [InlineData(TaskTerminalReason.Drained, "drained")]
    [InlineData(TaskTerminalReason.Fenced, "fenced")]
    [InlineData(TaskTerminalReason.Ttl, "ttl")]
    [InlineData(TaskTerminalReason.InputTimeout, "input_timeout")]
    public async Task Get_FailedTaskWithoutAResult_BuildsTheErrorFromTheReason(object reason, string name)
    {
        await using var harness = new ProtocolHarness();
        var silent = Guid.NewGuid();
        var spoken = Guid.NewGuid();
        Snapshots.PutFinished(harness, silent, TaskTerminalStatus.Failed, (TaskTerminalReason)reason);
        Snapshots.PutFinished(
            harness, spoken, TaskTerminalStatus.Failed, (TaskTerminalReason)reason, "Went wrong");

        var withoutMessage = (await ReadAsync(harness, silent))["error"]!.AsObject();
        var withMessage = (await ReadAsync(harness, spoken))["error"]!.AsObject();

        foreach (var error in new[] { withoutMessage, withMessage })
        {
            Assert.Equal(-32603, error["code"]!.GetValue<int>());
            Assert.Equal(name, error["data"]!["reason"]!.GetValue<string>());
        }

        Assert.Equal("Went wrong", withMessage["message"]!.GetValue<string>());
        Assert.NotEmpty(withoutMessage["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Req", "PRO-026")]
    public async Task Get_FailedTasksWithoutMessage_NameDifferentReasonsDifferently()
    {
        await using var harness = new ProtocolHarness(o => o.GetRateLimitBurst = 100);
        var messages = new List<string>();
        foreach (var reason in Enum.GetValues<TaskTerminalReason>().Where(r => r != TaskTerminalReason.None))
        {
            var taskId = Guid.NewGuid();
            Snapshots.PutFinished(harness, taskId, TaskTerminalStatus.Failed, reason);
            messages.Add((await ReadAsync(harness, taskId))["error"]!["message"]!.GetValue<string>());
        }

        Assert.Equal(messages.Count, messages.Distinct(StringComparer.Ordinal).Count());
    }
}
