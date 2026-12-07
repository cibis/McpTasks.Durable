using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Protocol;

public sealed class AdmissionTests
{
    /// <summary>With this many claims in 15 minutes one queued task adds one second of wait.</summary>
    private const long OnePerSecond = 900;

    private static void AssertRefused(McpReply reply, string reason, int retryAfterSeconds)
    {
        Assert.Equal(-32603, reply.Code);
        Assert.Equal(reason, reply.Data!["reason"]!.GetValue<string>());
        Assert.Equal(retryAfterSeconds, reply.Data!["retryAfterSeconds"]!.GetValue<int>());
    }

    [Fact]
    [Trait("Req", "PRO-001")]
    public async Task Admission_AcceptedCall_StoresOneQueuedTaskWithoutRunningTheTool()
    {
        await using var harness = new ProtocolHarness(o => o.TaskTtl = TimeSpan.FromHours(3));

        _ = (await harness.CallToolAsync()).Success;

        var task = Assert.Single(harness.Enqueued);
        Assert.Equal(FakeOwnerResolver.Default.Issuer, task.OwnerIssuer);
        Assert.Equal(FakeOwnerResolver.Default.Subject, task.OwnerSubject);
        Assert.Equal(ProtocolHarness.ToolName, task.ToolName);
        Assert.Equal(TimeSpan.FromHours(3), task.Ttl);
        Assert.NotEqual(Guid.Empty, task.TaskId);
        Assert.False(task.Request.IsEmpty);
        Assert.Equal(ConnectionPlane.Data, harness.Log.Of(Calls.Enqueue)[0].Argument<ConnectionPlane>(1));
        Assert.Equal(0, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-001")]
    public async Task Admission_AcceptedCall_RepliesWithTheStoredTask()
    {
        await using var harness = new ProtocolHarness(o => o.TaskTtl = TimeSpan.FromHours(3));
        var stored = harness.Provider.OnEnqueue;
        // What is read back differs from what was asked, so the reply shows where it comes from.
        harness.Provider.OnEnqueue = task => stored(task with { Ttl = TimeSpan.FromHours(2) });

        var result = (await harness.CallToolAsync()).Success;

        var task = Assert.Single(harness.Enqueued);
        Assert.Equal("task", result["resultType"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{32}$", result["taskId"]!.GetValue<string>());
        Assert.Equal(task.TaskId.ToString("N"), result["taskId"]!.GetValue<string>());
        Assert.Equal("working", result["status"]!.GetValue<string>());
        Assert.Equal("Queued", result["statusMessage"]!.GetValue<string>());
        Assert.Equal(ProtocolHarness.StoredCreatedAt, DateTimeOffset.Parse(
            result["createdAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(result["createdAt"]!.GetValue<string>(), result["lastUpdatedAt"]!.GetValue<string>());
        Assert.Equal((long)TimeSpan.FromHours(2).TotalMilliseconds, result["ttlMs"]!.GetValue<long>());
        // Queued with no statistics: 5 s, spread upwards (PRO-017, PRO-018).
        Assert.InRange(result["pollIntervalMs"]!.GetValue<long>(), 5_000, 6_000);
        Assert.False(result.ContainsKey("content"));
    }

    [Fact]
    [Trait("Req", "PRO-001")]
    public async Task Admission_TaskNotYetStored_DoesNotReply()
    {
        await using var harness = new ProtocolHarness();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stored = harness.Provider.OnEnqueue;
        harness.Provider.OnEnqueue = async task =>
        {
            await release.Task;
            await stored(task);
        };

        var call = harness.CallToolAsync();
        await ProtocolHarness.UntilAsync(() => harness.Enqueued.Count == 1, "the enqueue");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var repliedEarly = call.IsCompleted;
        release.SetResult();
        _ = (await call).Success;

        Assert.False(repliedEarly);
    }

    [Theory]
    [Trait("Req", "PRO-003")]
    [Trait("Req", "PRO-006")]
    [InlineData(99, true)]
    [InlineData(100, false)]
    [InlineData(101, false)]
    public async Task Admission_OwnerQueuedCount_RefusesAtTheLimit(int queued, bool accepted)
    {
        await using var harness = new ProtocolHarness();
        harness.Statements.OnCountQueued = (_, _) => queued;

        var reply = await harness.CallToolAsync();

        if (accepted)
        {
            _ = reply.Success;
            Assert.Single(harness.Enqueued);
        }
        else
        {
            AssertRefused(reply, "owner_queue_full", 5);
            Assert.Empty(harness.Enqueued);
        }
    }

    [Theory]
    [Trait("Req", "PRO-003")]
    [Trait("Req", "PRO-004")]
    [InlineData(1800, true)]
    [InlineData(1801, false)]
    public async Task Admission_EstimatedWait_RefusesOnlyAboveAdmissionMaxWait(long depth, bool accepted)
    {
        await using var harness = new ProtocolHarness();
        harness.Statistics.Set(depth, OnePerSecond);

        var reply = await harness.CallToolAsync();

        if (accepted)
        {
            _ = reply.Success;
        }
        else
        {
            AssertRefused(reply, "queue_wait", 60);
            Assert.Empty(harness.Enqueued);
        }
    }

    [Theory]
    [Trait("Req", "PRO-003")]
    [InlineData(9_999, true)]
    [InlineData(10_000, false)]
    public async Task Admission_FleetDepth_RefusesAtMaxQueuedTasks(long depth, bool accepted)
    {
        // So many claims that the estimated wait stays low.
        await using var harness = new ProtocolHarness();
        harness.Statistics.Set(depth, 9_000_000);

        var reply = await harness.CallToolAsync();

        if (accepted)
        {
            _ = reply.Success;
        }
        else
        {
            AssertRefused(reply, "queue_full", 5);
            Assert.Empty(harness.Enqueued);
        }
    }

    [Fact]
    [Trait("Req", "PRO-003")]
    public async Task Admission_AllLimitsExceeded_RefusesForTheOwnerFirst()
    {
        await using var harness = new ProtocolHarness();
        harness.Statements.OnCountQueued = (_, _) => 100;
        harness.Statistics.Set(20_000, OnePerSecond);

        var reply = await harness.CallToolAsync();

        AssertRefused(reply, "owner_queue_full", 60);
    }

    [Fact]
    [Trait("Req", "PRO-003")]
    public async Task Admission_WaitAndDepthExceeded_RefusesForTheWait()
    {
        await using var harness = new ProtocolHarness();
        harness.Statistics.Set(20_000, OnePerSecond);

        var reply = await harness.CallToolAsync();

        AssertRefused(reply, "queue_wait", 60);
    }

    [Theory]
    [Trait("Req", "PRO-004")]
    [InlineData(10, 9, true)]
    [InlineData(10, 10, false)]
    [InlineData(0, 0, true)]
    public async Task Admission_FewClaimsInTheWindow_SkipsTheWaitCheck(int minClaims, long claims, bool accepted)
    {
        await using var harness = new ProtocolHarness(o => o.AdmissionMinClaims = minClaims);
        harness.Statistics.Set(9_000, claims);

        var reply = await harness.CallToolAsync();

        if (accepted)
        {
            _ = reply.Success;
        }
        else
        {
            AssertRefused(reply, "queue_wait", 60);
        }
    }

    [Fact]
    [Trait("Req", "PRO-004")]
    public async Task Admission_UnknownEstimate_StillChecksTheFleetDepth()
    {
        await using var harness = new ProtocolHarness();
        harness.Statistics.Set(10_000, 0);

        var reply = await harness.CallToolAsync();

        AssertRefused(reply, "queue_full", 5);
    }

    [Fact]
    [Trait("Req", "PRO-004")]
    [Trait("Req", "PRO-005")]
    public async Task Admission_NoStatisticsYet_AcceptsOnTheOwnerCountAlone()
    {
        await using var harness = new ProtocolHarness();

        _ = (await harness.CallToolAsync()).Success;

        Assert.Equal(1, harness.Log.Count(Calls.CountQueued));
        Assert.Equal(0, harness.Log.Count(Calls.Statistics));
    }

    [Fact]
    [Trait("Req", "PRO-005")]
    public async Task Admission_OldStatistics_AreStillUsed()
    {
        await using var harness = new ProtocolHarness();
        harness.Statistics.Set(1_801, OnePerSecond, age: TimeSpan.FromHours(1));

        var reply = await harness.CallToolAsync();

        AssertRefused(reply, "queue_wait", 60);
    }

    [Fact]
    [Trait("Req", "PRO-005")]
    public async Task Admission_Deciding_QueriesOnlyTheOwnersQueuedCount()
    {
        await using var harness = new ProtocolHarness();
        harness.Statistics.Set(1_801, OnePerSecond);

        _ = (await harness.CallToolAsync()).Failure;

        var queries = harness.DatabaseCalls.Where(c => c.Name != Calls.OpenConnection).ToList();
        var count = Assert.Single(queries);
        Assert.Equal(Calls.CountQueued, count.Name);
        Assert.Equal(ConnectionPlane.Data, count.Argument<ConnectionPlane>(0));
        Assert.Equal(FakeOwnerResolver.Default.Issuer, count.Argument<string>(1));
        Assert.Equal(FakeOwnerResolver.Default.Subject, count.Argument<string>(2));
    }

    [Theory]
    [Trait("Req", "PRO-006")]
    [InlineData(1, 5)]
    [InlineData(50, 5)]
    [InlineData(51, 6)]
    [InlineData(100, 10)]
    [InlineData(101, 11)]
    [InlineData(600, 60)]
    [InlineData(5_000, 60)]
    public async Task Refusal_KnownEstimate_HintsATenthOfTheWaitClamped(long depth, int retryAfterSeconds)
    {
        await using var harness = new ProtocolHarness();
        harness.Statistics.Set(depth, OnePerSecond);
        harness.Statements.OnCountQueued = (_, _) => 100;

        var reply = await harness.CallToolAsync();

        AssertRefused(reply, "owner_queue_full", retryAfterSeconds);
    }

    [Theory]
    [Trait("Req", "PRO-006")]
    [InlineData("owner_queue_full", CallRejectionReason.OwnerQueueFull)]
    [InlineData("queue_wait", CallRejectionReason.QueueWait)]
    [InlineData("queue_full", CallRejectionReason.QueueFull)]
    [InlineData("fenced", CallRejectionReason.Fenced)]
    public async Task Refusal_EachReason_IsCountedOnceAndStoresNothing(string reason, object counted)
    {
        await using var harness = new ProtocolHarness();
        switch (reason)
        {
            case "owner_queue_full":
                harness.Statements.OnCountQueued = (_, _) => 100;
                break;
            case "queue_wait":
                harness.Statistics.Set(1_801, OnePerSecond);
                break;
            case "queue_full":
                harness.Statistics.Set(10_000, 0);
                break;
            default:
                harness.State.Fence();
                break;
        }

        var reply = await harness.CallToolAsync();

        Assert.Equal(reason, reply.Data!["reason"]!.GetValue<string>());
        Assert.Equal((CallRejectionReason)counted, Assert.Single(harness.Metrics.Rejections));
        Assert.Empty(harness.Enqueued);
        Assert.Equal(0, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-006")]
    public async Task Admission_AcceptedCall_CountsNoRejection()
    {
        await using var harness = new ProtocolHarness();

        _ = (await harness.CallToolAsync()).Success;

        Assert.Empty(harness.Metrics.Rejections);
    }

    [Fact]
    [Trait("Req", "PRO-008")]
    public async Task Admission_FencedInstance_RefusesWithoutADatabaseQuery()
    {
        await using var harness = new ProtocolHarness();
        harness.State.Fence();

        var reply = await harness.CallToolAsync();

        AssertRefused(reply, "fenced", 5);
        Assert.Empty(harness.DatabaseCalls);
    }

    [Fact]
    [Trait("Req", "PRO-007")]
    [Trait("Req", "PRO-006")]
    public async Task Admission_ConnectionWaitAboveTheThreshold_IsShed()
    {
        await using var harness = new ProtocolHarness();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Provider.HoldOpen = _ => release.Task;

        var call = harness.CallToolAsync();
        await ProtocolHarness.UntilAsync(
            () => harness.Time.HasTimerDueWithin(TimeSpan.FromSeconds(2)), "the shed timer");
        harness.Time.Advance(TimeSpan.FromSeconds(2.001));
        var reply = await call;

        AssertRefused(reply, "shed", 5);
        Assert.Equal(CallRejectionReason.Shed, Assert.Single(harness.Metrics.Rejections));
        Assert.Empty(harness.Enqueued);
        release.SetResult();
    }

    [Fact]
    [Trait("Req", "PRO-007")]
    public async Task Admission_ConnectionArrivingAfterShed_IsClosedAndItsWaitRecorded()
    {
        await using var harness = new ProtocolHarness();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Provider.HoldOpen = _ => release.Task;
        var call = harness.CallToolAsync();
        await ProtocolHarness.UntilAsync(
            () => harness.Time.HasTimerDueWithin(TimeSpan.FromSeconds(2)), "the shed timer");
        harness.Time.Advance(TimeSpan.FromSeconds(3));
        _ = (await call).Failure;

        release.SetResult();

        await ProtocolHarness.UntilAsync(
            () => harness.Log.Of(Calls.OpenConnection) is [var open]
                && open.Argument<FakeDbConnection>(0).State == System.Data.ConnectionState.Closed,
            "the late connection to be closed");
        await ProtocolHarness.UntilAsync(() => harness.Log.Count(Calls.PoolWait) > 0, "the pool wait");
        var wait = Assert.Single(harness.Log.Of(Calls.PoolWait));
        Assert.Equal(McpTasksPool.Main, wait.Argument<McpTasksPool>(0));
        Assert.True(wait.Argument<TimeSpan>(1) >= TimeSpan.FromSeconds(2));
    }

    [Fact]
    [Trait("Req", "PRO-007")]
    public async Task Admission_ConnectionWaitBelowTheThreshold_IsAcceptedAndRecorded()
    {
        await using var harness = new ProtocolHarness();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0;
        harness.Provider.HoldOpen = _ => Interlocked.Increment(ref opens) == 1 ? release.Task : null;
        var call = harness.CallToolAsync();
        await ProtocolHarness.UntilAsync(
            () => harness.Time.HasTimerDueWithin(TimeSpan.FromSeconds(2)), "the shed timer");

        harness.Time.Advance(TimeSpan.FromSeconds(1.9));
        release.SetResult();
        _ = (await call).Success;

        Assert.Single(harness.Enqueued);
        Assert.Contains(
            harness.Log.Of(Calls.PoolWait),
            c => c.Argument<McpTasksPool>(0) == McpTasksPool.Main
                && c.Argument<TimeSpan>(1) == TimeSpan.FromSeconds(1.9));
    }

    [Fact]
    [Trait("Req", "PRO-009")]
    [Trait("Req", "PRO-056")]
    public async Task StoredRequest_Admitted_IsEncryptedWithVersionOne()
    {
        await using var harness = new ProtocolHarness();
        harness.Owners.OnResolve = _ => new("https://secret-issuer.example", "secret-subject");

        var task = await harness.AdmitAsync(new JsonObject { ["note"] = "secret-argument" });

        Assert.Equal("1", task.ToolVersion);
        var text = Encoding.UTF8.GetString(task.Request.Span);
        Assert.DoesNotContain("secret-argument", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-subject", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-issuer", text, StringComparison.Ordinal);
        Assert.DoesNotContain(ProtocolHarness.ToolName + "\"", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "PRO-009")]
    public async Task StoredRequest_OnAnotherInstanceWithTheKeyRing_RunsTheSameCall()
    {
        var keys = new EphemeralDataProtectionProvider();
        void ShareKeys(IServiceCollection services) => services.AddSingleton<IDataProtectionProvider>(keys);

        await using var first = new ProtocolHarness(services: ShareKeys);
        await using var second = new ProtocolHarness(services: ShareKeys);
        var meta = McpTestConnection.Meta();
        meta["example.com/trace"] = "abc";
        var task = await first.AdmitAsync(new JsonObject { ["note"] = "hello" }, meta);
        string? name = null;
        string? note = null;
        string? trace = null;
        string? subject = null;
        second.Tool = (_, context, _, _) =>
        {
            name = context.Params!.Name;
            note = context.Params.Arguments!["note"].GetString();
            trace = context.Params.Meta!["example.com/trace"]!.GetValue<string>();
            subject = context.User!.FindFirst("sub")!.Value;
            return Task.FromResult(ProtocolHarness.TextResult("ok"));
        };

        var outcome = await second.InvokeAsync(task);

        Assert.False(outcome.Failed);
        Assert.Equal(ProtocolHarness.ToolName, name);
        Assert.Equal("hello", note);
        Assert.Equal("abc", trace);
        Assert.Equal(FakeOwnerResolver.Default.Subject, subject);
    }

    [Fact]
    [Trait("Req", "PRO-016")]
    public async Task EstimatedWaitGauge_FromStartup_FollowsTheEstimate()
    {
        await using var harness = new ProtocolHarness();

        await harness.StartAsync();

        var source = harness.Metrics.EstimatedWaitSource;
        Assert.NotNull(source);
        Assert.Null(source());
        harness.Statistics.Set(100, 9);
        Assert.Null(source());
        harness.Statistics.Set(100, OnePerSecond);
        Assert.Equal(TimeSpan.FromSeconds(100), source());
        harness.Statistics.Set(0, OnePerSecond);
        Assert.Equal(TimeSpan.Zero, source());
    }
}
