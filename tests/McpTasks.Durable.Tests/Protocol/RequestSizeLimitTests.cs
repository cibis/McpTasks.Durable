using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>PRO-079 (answer keys), PRO-080 (arguments size), PRO-081 (answer size).</summary>
public sealed class RequestSizeLimitTests
{
    private const string Marker = "payload-marker-7731";

    private static JsonObject Accept(string name) => new()
    {
        ["action"] = "accept",
        ["content"] = new JsonObject { ["name"] = name },
    };

    private static ProtocolHarness Small() => new(o =>
    {
        o.MaxArgumentsBytes = 1024;
        o.MaxAnswerBytes = 1024;
    });

    private static void AssertNoDatabaseUse(ProtocolHarness harness) => Assert.Empty(harness.DatabaseCalls);

    private static void AssertNoPayloadInLogs(ProtocolHarness harness, params string[] values) =>
        Assert.DoesNotContain(
            harness.Logs.Entries,
            e => values.Any(v => e.Message.Contains(v, StringComparison.Ordinal)));

    // PRO-079

    [Fact]
    [Trait("Req", "PRO-079")]
    public async Task Update_MoreThan32Keys_FailsNamingTheLimitBeforeAnyDatabaseUse()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());
        var answers = new JsonObject();
        var keys = Enumerable.Range(0, 33).Select(_ => Guid.NewGuid().ToString("N")).ToList();
        foreach (var key in keys)
        {
            answers[key] = Accept(Marker);
        }

        var reply = await harness.UpdateAsync(taskId.ToString("N"), answers);

        Assert.Equal(-32602, reply.Code);
        Assert.Contains("32", reply.Message, StringComparison.Ordinal);
        Assert.All(keys, key => Assert.DoesNotContain(key, reply.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(Marker, reply.Message, StringComparison.Ordinal);
        AssertNoDatabaseUse(harness);
        Assert.Equal(0, harness.Log.Count(Calls.TryDeliverAnswer));
        Assert.Equal(1, harness.Log.Count(Calls.ResolveOwner));
    }

    [Fact]
    [Trait("Req", "PRO-079")]
    public async Task Update_MoreThan32KeysThatAreNoRequestIds_AreCountedToo()
    {
        await using var harness = new ProtocolHarness();
        var answers = new JsonObject();
        for (var i = 0; i < 33; i++)
        {
            answers[$"not-an-id-{i}"] = Accept("x");
        }

        var reply = await harness.UpdateAsync(Guid.NewGuid().ToString("N"), answers);

        Assert.Equal(-32602, reply.Code);
        AssertNoDatabaseUse(harness);
    }

    [Fact]
    [Trait("Req", "PRO-079")]
    public async Task Update_Exactly32Keys_IsAcknowledged()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());
        var answers = new JsonObject();
        for (var i = 0; i < 32; i++)
        {
            answers[Guid.NewGuid().ToString("N")] = Accept("x");
        }

        _ = (await harness.UpdateAsync(taskId.ToString("N"), answers)).Success;
    }

    [Fact]
    [Trait("Req", "PRO-079")]
    [Trait("Req", "PRO-032")]
    public async Task Update_KeysThatAreNoRequestIds_CauseNoStatement()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());
        var answers = new JsonObject();
        for (var i = 0; i < 32; i++)
        {
            answers[$"not-an-id-{i}"] = Accept("x");
        }

        _ = (await harness.UpdateAsync(taskId.ToString("N"), answers)).Success;

        Assert.Equal(0, harness.Log.Count(Calls.WriteAnswer));
        Assert.Equal(0, harness.Log.Count(Calls.TryDeliverAnswer));
    }

    [Fact]
    [Trait("Req", "PRO-079")]
    [Trait("Req", "PRO-078")]
    public async Task Update_TooManyKeysAfterTheBucketIsEmpty_IsRateLimitedFirst()
    {
        await using var harness = new ProtocolHarness(o => o.WriteRateLimitBurst = 1);
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());
        _ = (await harness.UpdateAsync(taskId.ToString("N"), new JsonObject())).Success;
        var answers = new JsonObject();
        for (var i = 0; i < 33; i++)
        {
            answers[Guid.NewGuid().ToString("N")] = Accept("x");
        }

        var reply = await harness.UpdateAsync(taskId.ToString("N"), answers);

        Assert.Equal(-32603, reply.Code);
        Assert.Equal("rate_limited", reply.Data!["reason"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Req", "PRO-079")]
    [Trait("Req", "PRO-033")]
    public async Task Update_RetriedAnswerAlreadyStored_IsHandedToExecutionAgainAndSignalledAgain()
    {
        FakeSignalPublisher? publisher = null;
        await using var harness = new ProtocolHarness(
            services: services => services.AddSingleton<ISignalPublisher>(_ => publisher!));
        publisher = new FakeSignalPublisher(harness.Log);
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);
        harness.Executor.OnTryDeliverAnswer = (_, _) => false;
        var answers = new JsonObject { [requestId.ToString("N")] = Accept("Ada") };

        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.Written;
        _ = (await harness.UpdateAsync(taskId.ToString("N"), answers)).Success;
        harness.Provider.OnWriteAnswer = _ => AnswerWriteOutcome.AlreadyAnswered;
        _ = (await harness.UpdateAsync(taskId.ToString("N"), answers.DeepClone().AsObject())).Success;

        Assert.Equal(2, harness.Log.Count(Calls.TryDeliverAnswer));
        Assert.Equal(2, publisher.Notified.Count);
        Assert.All(
            publisher.Notified,
            n => Assert.Equal(new McpTaskSignal(McpTaskSignalKind.Answered, taskId, requestId), n.Signal));
    }

    // PRO-080

    [Fact]
    [Trait("Req", "PRO-080")]
    public async Task ToolsCall_ParamsOverMaxArgumentsBytes_IsInvalidParamsAndStoresNothing()
    {
        await using var harness = Small();

        var reply = await harness.CallToolAsync(
            arguments: new JsonObject { ["text"] = Marker + new string('a', 1500) });

        Assert.Equal(-32602, reply.Code);
        Assert.Equal("The call is larger than the allowed MaxArgumentsBytes.", reply.Message);
        Assert.True(reply.Data is null || reply.Data["reason"] is null && reply.Data["retryAfterSeconds"] is null);
        Assert.Empty(harness.Enqueued);
        Assert.Equal(0, harness.ToolRuns);
        AssertNoDatabaseUse(harness);
        Assert.Equal(1, harness.Log.Count(Calls.ResolveOwner));
        Assert.Empty(harness.Log.Of(FakeSignalPublisher.Announce, FakeSignalPublisher.Enqueued, FakeSignalPublisher.ToLeader));
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Fact]
    [Trait("Req", "PRO-080")]
    public async Task ToolsCall_ParamsOverMaxArgumentsBytes_IsLoggedAtWarningNamingTheLimitWithoutPayloadOrSize()
    {
        await using var harness = Small();
        var text = Marker + new string('a', 1500);

        _ = (await harness.CallToolAsync(arguments: new JsonObject { ["text"] = text })).Failure;

        var warning = Assert.Single(harness.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.StartsWith("McpTasks.Durable", StringComparison.Ordinal));
        Assert.Contains("MaxArgumentsBytes", warning.Message, StringComparison.Ordinal);
        AssertNoPayloadInLogs(harness, Marker);
    }

    [Fact]
    [Trait("Req", "PRO-080")]
    public async Task ToolsCall_ParamsUnderMaxArgumentsBytes_IsAdmitted()
    {
        await using var harness = Small();

        var reply = await harness.CallToolAsync(arguments: new JsonObject { ["text"] = new string('a', 200) });

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
        Assert.Single(harness.Enqueued);
    }

    [Fact]
    [Trait("Req", "PRO-080")]
    public async Task ToolsCall_LargerLimit_AdmitsWhatTheDefaultLimitRefuses()
    {
        await using var harness = new ProtocolHarness(o =>
        {
            o.MaxArgumentsBytes = 1024;
        });
        await using var larger = new ProtocolHarness(o => o.MaxArgumentsBytes = 16 * 1024);
        var arguments = new JsonObject { ["text"] = new string('a', 4000) };

        _ = (await harness.CallToolAsync(arguments: arguments.DeepClone().AsObject())).Failure;
        var reply = await larger.CallToolAsync(arguments: arguments);

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Req", "PRO-080")]
    public async Task ToolsCall_LimitIsInBytesNotCharacters()
    {
        await using var harness = Small();

        // About 500 characters, but over 1 000 bytes of UTF-8 (and more of the request around them).
        var reply = await harness.CallToolAsync(
            arguments: new JsonObject { ["text"] = new string('\u00e9', 500) });

        Assert.Equal(-32602, reply.Code);
    }

    [Fact]
    [Trait("Req", "PRO-080")]
    [Trait("Req", "PRO-083")]
    public async Task ToolsCall_OwnerTooLongAndParamsTooLarge_IsRefusedForTheOwnerFirst()
    {
        await using var harness = Small();
        harness.Owners.OnResolve = _ => new McpTaskOwner(new string('i', 401), "alice");

        var reply = await harness.CallToolAsync(arguments: new JsonObject { ["text"] = new string('a', 1500) });

        Assert.Equal(-32600, reply.Code);
    }

    // PRO-081

    [Fact]
    [Trait("Req", "PRO-081")]
    public async Task Update_AnswerOverMaxAnswerBytes_FailsNothingWrittenOrDelivered()
    {
        await using var harness = Small();
        var taskId = Guid.NewGuid();
        var big = Guid.NewGuid();
        var small = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, big, small);
        var bigKey = big.ToString("N");

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject
            {
                [small.ToString("N")] = Accept("Ada"),
                [bigKey] = Accept(Marker + new string('a', 1500)),
            });

        Assert.Equal(-32602, reply.Code);
        Assert.Contains("MaxAnswerBytes", reply.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(bigKey, reply.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(small.ToString("N"), reply.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, reply.Message, StringComparison.Ordinal);
        Assert.Equal(0, harness.Log.Count(Calls.WriteAnswer));
        Assert.Equal(0, harness.Log.Count(Calls.TryDeliverAnswer));
        var warning = Assert.Single(harness.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.StartsWith("McpTasks.Durable", StringComparison.Ordinal));
        Assert.Contains("MaxAnswerBytes", warning.Message, StringComparison.Ordinal);
        AssertNoPayloadInLogs(harness, Marker, bigKey);
    }

    [Fact]
    [Trait("Req", "PRO-081")]
    public async Task Update_AnswerUnderMaxAnswerBytes_IsWritten()
    {
        await using var harness = Small();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);

        _ = (await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [requestId.ToString("N")] = Accept(new string('a', 500)) })).Success;

        Assert.Single(harness.Log.Of(Calls.WriteAnswer));
    }

    [Fact]
    [Trait("Req", "PRO-081")]
    public async Task Update_AnswerSizeIsInBytesNotCharacters()
    {
        await using var harness = Small();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [requestId.ToString("N")] = Accept(new string('\u00e9', 600)) });

        Assert.Equal(-32602, reply.Code);
        Assert.Equal(0, harness.Log.Count(Calls.WriteAnswer));
    }

    [Fact]
    [Trait("Req", "PRO-081")]
    public async Task Update_OversizedAnswerToAnUnknownRequestId_IsMeasuredToo()
    {
        await using var harness = Small();
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [Guid.NewGuid().ToString("N")] = Accept(new string('a', 1500)) });

        Assert.Equal(-32602, reply.Code);
        Assert.Contains("MaxAnswerBytes", reply.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "PRO-081")]
    public async Task Update_OversizedAnswerUnderAKeyThatIsNoRequestId_IsNotMeasured()
    {
        await using var harness = Small();
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());

        _ = (await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { ["not-an-id"] = Accept(new string('a', 1500)) })).Success;

        Assert.Equal(0, harness.Log.Count(Calls.WriteAnswer));
    }

    [Fact]
    [Trait("Req", "PRO-081")]
    [Trait("Req", "PRO-034")]
    public async Task Update_OversizedAndMalformedAnswer_IsRefusedForItsSizeFirst()
    {
        await using var harness = Small();
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, requestId);

        var reply = await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject
            {
                [requestId.ToString("N")] = new JsonObject
                {
                    ["action"] = "bogus",
                    ["content"] = new string('a', 1500),
                },
            });

        Assert.Equal(-32602, reply.Code);
        Assert.Contains("MaxAnswerBytes", reply.Message, StringComparison.Ordinal);
    }
}
