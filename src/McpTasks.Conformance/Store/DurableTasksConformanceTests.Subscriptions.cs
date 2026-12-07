using System.Text.Json.Nodes;
using McpTasks.Conformance.Harness;
using Xunit;

#pragma warning disable CS1591 // The name of a test says what it requires.
#pragma warning disable CA1707 // Behaviour_Condition_Expected.

namespace McpTasks.Conformance;

// subscriptions/listen (PRO-070).
public abstract partial class DurableTasksConformanceTests<TFixture>
{
    private const string Acknowledgement = "notifications/subscriptions/acknowledged";

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-070")]
    public async Task Listen_ForTaskNotificationsWithoutTheExtension_IsRefusedBeforeAnyAcknowledgement()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var task = await client.CreateTaskAsync(ConformanceTools.Block, NewKey());

        var reply = await ListenAsync(client, new JsonObject { ["taskIds"] = new JsonArray(task.TaskId) }, false);

        // The error is the first message of the reply.
        var error = reply.RequireError();
        Assert.Equal(-32021, error.Code);
        Assert.True(
            error.Data?["requiredCapabilities"]?["extensions"]?[McpConnection.TasksExtension] is not null,
            reply.ToString());
        Assert.Equal(400, reply.HttpStatus);
        Assert.DoesNotContain(Acknowledgement, reply.Raw, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"toolsListChanged":true}""")]
    [InlineData("""{"toolsListChanged":true,"taskIds":[]}""")]
    [InlineData("""{"toolsListChanged":true,"taskIds":null}""")]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-070")]
    public async Task Listen_WithoutTaskIdsAndWithoutTheExtension_IsAcknowledged(string notifications)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var reply = await ListenAsync(client, JsonNode.Parse(notifications)!.AsObject(), false);

        AssertAcknowledgement(reply);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-070")]
    public async Task Listen_ForTaskNotificationsWithTheExtension_IsAcknowledgedWithoutAnyTaskId()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var task = await client.CreateTaskAsync(ConformanceTools.Block, NewKey());

        var reply = await ListenAsync(client, new JsonObject { ["taskIds"] = new JsonArray(task.TaskId) }, true);

        AssertAcknowledgement(reply);
        Assert.DoesNotContain(task.TaskId, reply.Raw, StringComparison.Ordinal);
    }

    private static Task<McpReply> ListenAsync(McpConnection client, JsonObject notifications, bool declareTasks) =>
        client.ListenAsync(McpConnection.Request(
            "subscriptions/listen",
            null,
            new JsonObject { ["notifications"] = notifications },
            declareTasks: declareTasks));

    private static void AssertAcknowledgement(McpReply reply)
    {
        Assert.Equal(200, reply.HttpStatus);
        Assert.Null(reply.Error);
        var message = Assert.IsType<JsonObject>(JsonNode.Parse(reply.Raw));
        Assert.Equal(Acknowledgement, (string?)message["method"]);
    }
}
