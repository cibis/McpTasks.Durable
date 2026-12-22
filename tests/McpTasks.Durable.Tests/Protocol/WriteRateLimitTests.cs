using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>PRO-078: the per-owner token bucket shared by <c>tasks/update</c> and <c>tasks/cancel</c>.</summary>
public sealed class WriteRateLimitTests
{
    private static Task<McpReply> WriteAsync(ProtocolHarness harness, bool update, Guid taskId) =>
        update
            ? harness.UpdateAsync(taskId.ToString("N"), new JsonObject())
            : harness.CancelAsync(taskId.ToString("N"));

    private static void AssertRateLimited(McpReply refused)
    {
        Assert.Equal(-32603, refused.Code);
        Assert.Equal("rate_limited", refused.Data!["reason"]!.GetValue<string>());
        Assert.Equal(1, refused.Data!["retryAfterSeconds"]!.GetValue<int>());
    }

    [Theory]
    [Trait("Req", "PRO-078")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_BeyondTheBurst_RefusesBeforeAnyDatabaseUse(bool update)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        for (var i = 0; i < 20; i++)
        {
            _ = (await WriteAsync(harness, update, taskId)).Success;
        }

        var databaseCalls = harness.DatabaseCalls.Count;
        var resolved = harness.Log.Count(Calls.ResolveOwner);
        var refused = await WriteAsync(harness, update, taskId);

        AssertRateLimited(refused);
        Assert.Equal(resolved + 1, harness.Log.Count(Calls.ResolveOwner));
        Assert.Equal(databaseCalls, harness.DatabaseCalls.Count);
        Assert.Equal(CallRejectionReason.RateLimited, Assert.Single(harness.Metrics.Rejections));
    }

    [Fact]
    [Trait("Req", "PRO-078")]
    public async Task Write_Refused_IsLoggedAtWarningWithoutOwnerTaskOrPayload()
    {
        await using var harness = new ProtocolHarness(o => o.WriteRateLimitBurst = 1);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        _ = (await harness.CancelAsync(taskId.ToString("N"))).Success;
        var before = harness.Logs.Entries.Count;

        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject { ["marker-payload"] = 1 })).Failure;

        var entries = harness.Logs.Entries.Skip(before).ToList();
        Assert.Contains(entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(
            entries,
            e => e.Message.Contains(FakeOwnerResolver.Default.Subject, StringComparison.Ordinal)
                || e.Message.Contains(FakeOwnerResolver.Default.Issuer, StringComparison.Ordinal)
                || e.Message.Contains(taskId.ToString("N"), StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("marker-payload", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "PRO-078")]
    public async Task Write_UpdateAndCancel_ShareOneBucket()
    {
        await using var harness = new ProtocolHarness(o => o.WriteRateLimitBurst = 3);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);

        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Success;
        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Success;
        _ = (await harness.CancelAsync(taskId.ToString("N"))).Success;

        AssertRateLimited(await harness.UpdateAsync(taskId.ToString("N"), new JsonObject()));
        AssertRateLimited(await harness.CancelAsync(taskId.ToString("N")));
    }

    [Fact]
    [Trait("Req", "PRO-078")]
    [Trait("Req", "PRO-011")]
    public async Task Write_Exhausted_DoesNotUseUpTheGetBucket()
    {
        await using var harness = new ProtocolHarness(o => o.WriteRateLimitBurst = 1);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Success;
        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Failure;

        for (var i = 0; i < 20; i++)
        {
            _ = (await harness.GetAsync(taskId)).Success;
        }
    }

    [Fact]
    [Trait("Req", "PRO-078")]
    [Trait("Req", "PRO-011")]
    public async Task Get_Exhausted_DoesNotUseUpTheWriteBucket()
    {
        await using var harness = new ProtocolHarness(o => o.GetRateLimitBurst = 1);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        _ = (await harness.GetAsync(taskId)).Success;
        _ = (await harness.GetAsync(taskId)).Failure;

        for (var i = 0; i < 20; i++)
        {
            _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Success;
        }

        AssertRateLimited(await harness.CancelAsync(taskId.ToString("N")));
    }

    [Fact]
    [Trait("Req", "PRO-078")]
    public async Task Write_AsTimePasses_RefillsAtTheRate()
    {
        await using var harness = new ProtocolHarness(o =>
        {
            o.WriteRateLimitBurst = 2;
            o.WriteRateLimitPerSecond = 5;
        });
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Success;
        _ = (await harness.CancelAsync(taskId.ToString("N"))).Success;
        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Failure;

        harness.Time.Advance(TimeSpan.FromMilliseconds(100));
        var tooEarly = await harness.CancelAsync(taskId.ToString("N"));
        harness.Time.Advance(TimeSpan.FromMilliseconds(101));
        var refilled = await harness.UpdateAsync(taskId.ToString("N"), new JsonObject());
        var again = await harness.UpdateAsync(taskId.ToString("N"), new JsonObject());

        _ = tooEarly.Failure;
        _ = refilled.Success;
        _ = again.Failure;
    }

    [Fact]
    [Trait("Req", "PRO-078")]
    public async Task Write_OneOwnerExhausted_DoesNotLimitAnother()
    {
        await using var harness = new ProtocolHarness(o => o.WriteRateLimitBurst = 1);
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        _ = (await harness.CancelAsync(taskId.ToString("N"))).Success;
        _ = (await harness.CancelAsync(taskId.ToString("N"))).Failure;

        harness.Owners.OnResolve = _ => new McpTaskOwner(FakeOwnerResolver.Default.Issuer, "bob");
        var other = await harness.CancelAsync(taskId.ToString("N"));

        // Bob does not own the task: he is told so, not that he is too fast.
        Assert.Equal(-32602, other.Code);
    }

    [Theory]
    [Trait("Req", "PRO-078")]
    [Trait("Req", "HST-051")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_DefaultBucket_HoldsTwentyAndRefillsFivePerSecond(bool update)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.Put(harness, taskId, ActiveTaskStatus.Working);
        for (var i = 0; i < 20; i++)
        {
            _ = (await WriteAsync(harness, update, taskId)).Success;
        }

        _ = (await WriteAsync(harness, update, taskId)).Failure;
        harness.Time.Advance(TimeSpan.FromMilliseconds(201));

        _ = (await WriteAsync(harness, update, taskId)).Success;
        _ = (await WriteAsync(harness, update, taskId)).Failure;
    }
}
