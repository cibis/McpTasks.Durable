using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>PRO-083: an owner whose issuer or subject is over 400 UTF-16 characters is refused.</summary>
public sealed class OwnerLengthTests
{
    private static Task<McpReply> SendAsync(ProtocolHarness harness, string method) => method switch
    {
        "tools/call" => harness.CallToolAsync(),
        "tasks/get" => harness.GetAsync(Guid.NewGuid()),
        "tasks/update" => harness.UpdateAsync(Guid.NewGuid().ToString("N"), new JsonObject()),
        _ => harness.CancelAsync(Guid.NewGuid().ToString("N")),
    };

    [Theory]
    [Trait("Req", "PRO-083")]
    [InlineData("tools/call", true)]
    [InlineData("tools/call", false)]
    [InlineData("tasks/get", true)]
    [InlineData("tasks/get", false)]
    [InlineData("tasks/update", true)]
    [InlineData("tasks/update", false)]
    [InlineData("tasks/cancel", true)]
    [InlineData("tasks/cancel", false)]
    public async Task OwnerOver400Characters_IsRefusedLikeAMissingOwnerBeforeAnyDatabaseUse(
        string method, bool issuer)
    {
        await using var harness = new ProtocolHarness();
        var longValue = "LONGVALUE" + new string('x', 392);
        Assert.Equal(401, longValue.Length);
        harness.Owners.OnResolve = _ => issuer
            ? new McpTaskOwner(longValue, "alice")
            : new McpTaskOwner("https://issuer.example", longValue);

        var reply = await SendAsync(harness, method);

        Assert.Equal(-32600, reply.Code);
        Assert.DoesNotContain("LONGVALUE", reply.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("LONGVALUE", reply.Failure.ToJsonString(), StringComparison.Ordinal);
        Assert.Empty(harness.DatabaseCalls);
        Assert.Empty(harness.Enqueued);
        Assert.Equal(0, harness.ToolRuns);
        Assert.Empty(harness.Metrics.Rejections);
        var warning = Assert.Single(harness.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.StartsWith("McpTasks.Durable", StringComparison.Ordinal));
        Assert.Null(warning.Exception);
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Message.Contains("LONGVALUE", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Exception is not null && e.Category.StartsWith("McpTasks.Durable", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "PRO-083")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolsCall_OwnerOfExactly400Characters_IsAdmitted(bool issuer)
    {
        await using var harness = new ProtocolHarness();
        var value = new string('x', 400);
        harness.Owners.OnResolve = _ => issuer
            ? new McpTaskOwner(value, "alice")
            : new McpTaskOwner("https://issuer.example", value);

        var reply = await harness.CallToolAsync();

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
    }

    [Theory]
    [Trait("Req", "PRO-083")]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public async Task ToolsCall_OwnerLengthIsCountedInUtf16Characters(int emoji, bool admitted)
    {
        await using var harness = new ProtocolHarness();
        var value = string.Concat(Enumerable.Repeat("\U0001F600", emoji));
        harness.Owners.OnResolve = _ => new McpTaskOwner("https://issuer.example", value);

        var reply = await harness.CallToolAsync();

        if (admitted)
        {
            _ = reply.Success;
        }
        else
        {
            Assert.Equal(-32600, reply.Code);
        }
    }
}
