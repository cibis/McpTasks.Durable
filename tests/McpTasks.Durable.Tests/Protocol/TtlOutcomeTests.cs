using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>What a client sees of a task the reaper ended for <c>ttl</c> while it is readable.</summary>
public sealed class TtlOutcomeTests
{
    [Fact]
    [Trait("Req", "PRO-027")]
    [Trait("Req", "PRO-026")]
    [Trait("Req", "STO-025")]
    public async Task EndedForTtl_WhileReadable_IsFailedWithTheGrownTtlAndAcknowledgesUpdateAndCancel()
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        // Moved a while after its expiry, and readable for one more TTL from then.
        var ended = Snapshots.Created + Snapshots.Ttl + TimeSpan.FromSeconds(4);
        var row = new FinishedTaskRow(
            taskId,
            FakeOwnerResolver.Default.Issuer,
            FakeOwnerResolver.Default.Subject,
            null,
            ProtocolHarness.ToolName,
            TaskTerminalStatus.Failed,
            TaskTerminalReason.Ttl,
            null,
            Snapshots.Created,
            1000,
            null,
            ended,
            null,
            ended + Snapshots.Ttl,
            ended + TimeSpan.FromHours(24));
        harness.Reader.Put(
            taskId,
            row.OwnerIssuer,
            row.OwnerSubject,
            new FinishedTaskSnapshot(row) { ResultLifetimeRemaining = Snapshots.Ttl });
        harness.Provider.OnMove = static (_, _) => Task.FromResult(MoveOutcome.AlreadyEnded);
        harness.Provider.OnWriteAnswer = static _ => AnswerWriteOutcome.TaskNotActive;

        var task = (await harness.GetAsync(taskId)).Success;
        var update = (await harness.UpdateAsync(
            taskId.ToString("N"),
            new JsonObject { [Guid.NewGuid().ToString("N")] = new JsonObject { ["action"] = "accept" } })).Success;
        var cancel = (await harness.CancelAsync(taskId.ToString("N"))).Success;

        Assert.Equal("failed", task["status"]!.GetValue<string>());
        Assert.Equal(-32603, task["error"]!["code"]!.GetValue<int>());
        Assert.Equal("ttl", task["error"]!["data"]!["reason"]!.GetValue<string>());
        Assert.Equal(
            (long)(ended + Snapshots.Ttl - Snapshots.Created).TotalMilliseconds,
            task["ttlMs"]!.GetValue<long>());
        Assert.Equal("complete", update["resultType"]!.GetValue<string>());
        Assert.Equal("complete", cancel["resultType"]!.GetValue<string>());
        Assert.Empty(harness.Registry.Cancelled);
    }
}
