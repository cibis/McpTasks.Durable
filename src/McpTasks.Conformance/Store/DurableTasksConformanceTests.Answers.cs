using System.Text.Json.Nodes;
using McpTasks.Conformance.Harness;
using Xunit;

#pragma warning disable CS1591 // The name of a test says what it requires.
#pragma warning disable CA1707 // Behaviour_Condition_Expected.

namespace McpTasks.Conformance;

// The answers McpTasks refuses (PRO-034). MCP requires the check; IMcpTaskStore does not, so these tests
// are not part of the suite for any store.
public abstract partial class DurableTasksConformanceTests<TFixture>
{
    private const string UnfittingValue = "conformance-unfitting-value";

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-034")]
    public async Task Update_ElicitationAnswerThatDoesNotFit_IsRefusedAndTheQuestionStaysOpen()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);
        string[] unfitting =
        [
            // A number for the string property.
            """{"action":"accept","content":{"value":7}}""",
            // The required property is missing.
            $$$"""{"action":"accept","content":{"other":"{{{UnfittingValue}}}"}}""",
            """{"action":"accept"}""",
            $$$"""{"content":{"value":"{{{UnfittingValue}}}"}}""",
            $$$"""{"action":"{{{UnfittingValue}}}","content":{"value":"text"}}""",
            "null",
            $"\"{UnfittingValue}\"",
            "[]",
        ];

        foreach (var answer in unfitting)
        {
            await AssertRefusedAnswersAsync(client, created.TaskId, input, (input, answer));

            var waiting = await client.ReadAsync(created.TaskId);
            Assert.Equal(TaskView.InputRequired, waiting.Status);
            Assert.Equal([input], waiting.InputRequests!.Select(request => request.Key));
        }

        Assert.Empty(Assert.Single(Probe.Runs(key)).Answers);
        AssertEmptyAcknowledgement(await client.UpdateAsync(created.TaskId, (input, "corrected")));
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        Assert.Equal("answer:corrected", completed.ResultText);
        Assert.Equal(["corrected"], Assert.Single(Probe.Runs(key)).Answers);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-034")]
    public async Task Update_OneAnswerOfACallDoesNotFit_NothingOfTheCallIsWritten()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.AskTwice, key);
        var both = await client.WaitForInputAsync(created.TaskId, requests: 2);
        var first = both.InputKey($"{key}/first");
        var second = both.InputKey($"{key}/second");

        // The fitting answer before and after the unfitting one.
        await AssertRefusedAnswersAsync(
            client,
            created.TaskId,
            second,
            (first, Accepted("refused-one")),
            (second, """{"action":"accept","content":{"value":7}}"""));
        await AssertRefusedAnswersAsync(
            client,
            created.TaskId,
            first,
            (first, """{"action":"accept","content":{"value":7}}"""),
            (second, Accepted("refused-two")));
        var waiting = await client.ReadAsync(created.TaskId);

        Assert.Equal(TaskView.InputRequired, waiting.Status);
        Assert.Equal(
            new[] { first, second }.Order(),
            waiting.InputRequests!.Select(request => request.Key).Order());
        (await client.UpdateAsync(created.TaskId, (first, "one"), (second, "two"))).RequireResult();
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        Assert.Equal("answers:one,two", completed.ResultText);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-034")]
    public async Task Update_DeclineOrCancelWithoutContent_IsAcceptedAndReachesTheTool(string action)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);

        AssertEmptyAcknowledgement(await client.UpdateRawAsync(
            created.TaskId, new JsonObject { [input] = new JsonObject { ["action"] = action } }));
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);

        Assert.Equal($"answer:{action}", completed.ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-021")]
    [Trait("Req", "PRO-032")]
    [Trait("Req", "PRO-034")]
    public async Task Update_UnfittingAnswerThatWouldBeIgnored_IsAcknowledgedForTheOwnerOnly()
    {
        var server = await StartAsync();
        var client = server.Connect(Caller.Alice);
        var other = server.Connect(Caller.Bob);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.AskTwice, key);
        var both = await client.WaitForInputAsync(created.TaskId, requests: 2);
        var first = both.InputKey($"{key}/first");
        var second = both.InputKey($"{key}/second");
        var unfitting = JsonNode.Parse("""{"action":"accept","content":{"value":7}}""")!;
        JsonObject Unfitting(string input) => new() { [input] = unfitting.DeepClone() };

        var foreign = await other.UpdateRawAsync(created.TaskId, Unfitting(second));
        (await client.UpdateAsync(created.TaskId, (first, "one"))).RequireResult();
        var unknownKey = await client.UpdateRawAsync(created.TaskId, Unfitting(MissingTaskId()));
        var answered = await client.UpdateRawAsync(created.TaskId, Unfitting(first));
        (await client.UpdateAsync(created.TaskId, (second, "two"))).RequireResult();
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        var finished = await client.UpdateRawAsync(created.TaskId, Unfitting(second));

        var error = foreign.RequireError();
        Assert.Equal(-32602, error.Code);
        Assert.Equal($"Unknown task: '{created.TaskId}'", error.Message);
        AssertEmptyAcknowledgement(unknownKey);
        AssertEmptyAcknowledgement(answered);
        AssertEmptyAcknowledgement(finished);
        Assert.Equal("answers:one,two", completed.ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-024")]
    [Trait("Req", "PRO-034")]
    [Trait("Req", "PRO-054")]
    public async Task Update_SamplingAnswer_IsRefusedUnlessItIsACompleteResult()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskDeclaringAsync(ConformanceTools.Sample, key, "sampling");
        var request = Assert.Single((await client.WaitForInputAsync(created.TaskId)).InputRequests!);
        const string content = """{"type":"text","text":"sampled"}""";
        string[] unfitting =
        [
            $$$"""{"model":"m","content":{{{content}}}}""",
            $$$"""{"role":"assistant","content":{{{content}}}}""",
            """{"role":"assistant","model":"m"}""",
            """{"role":"assistant","model":"m","content":"sampled"}""",
            """{"role":"assistant","model":"m","content":{"type":"conformance-no-such-type"}}""",
        ];

        Assert.Equal("sampling/createMessage", (string?)request.Value?["method"]);
        foreach (var answer in unfitting)
        {
            await AssertRefusedAnswersAsync(client, created.TaskId, request.Key, (request.Key, answer));
        }

        Assert.Equal(TaskView.InputRequired, (await client.ReadAsync(created.TaskId)).Status);
        AssertEmptyAcknowledgement(await client.UpdateRawAsync(
            created.TaskId,
            new JsonObject
            {
                [request.Key] = JsonNode.Parse($$$"""{"role":"assistant","model":"m","content":{{{content}}}}"""),
            }));
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        Assert.Equal("sample:sampled", completed.ResultText);
    }

    [Fact]
    [Trait("Req", "CNF-002")]
    [Trait("Req", "PRO-024")]
    [Trait("Req", "PRO-034")]
    [Trait("Req", "PRO-054")]
    public async Task Update_RootsAnswer_IsRefusedUnlessEveryRootHasAUri()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskDeclaringAsync(ConformanceTools.Roots, key, "roots");
        var request = Assert.Single((await client.WaitForInputAsync(created.TaskId)).InputRequests!);
        string[] unfitting =
        [
            "{}",
            """{"roots":"file:///conformance"}""",
            """{"roots":[{"name":"no uri"}]}""",
            """{"roots":[{"uri":"file:///conformance"},{"name":"no uri"}]}""",
        ];

        Assert.Equal("roots/list", (string?)request.Value?["method"]);
        foreach (var answer in unfitting)
        {
            await AssertRefusedAnswersAsync(client, created.TaskId, request.Key, (request.Key, answer));
        }

        Assert.Equal(TaskView.InputRequired, (await client.ReadAsync(created.TaskId)).Status);
        AssertEmptyAcknowledgement(await client.UpdateRawAsync(
            created.TaskId,
            new JsonObject { [request.Key] = JsonNode.Parse("""{"roots":[{"uri":"file:///conformance"}]}""") }));
        var completed = await client.WaitForStatusAsync(created.TaskId, TaskView.Completed);
        Assert.Equal("root:file:///conformance", completed.ResultText);
    }

    private static string Accepted(string value) =>
        new JsonObject { ["action"] = "accept", ["content"] = new JsonObject { ["value"] = value } }.ToJsonString();

    // Each answer is the JSON text of one input response. The error names the request that does not fit.
    private static async Task AssertRefusedAnswersAsync(
        McpConnection client, string taskId, string unfittingKey, params (string Key, string Json)[] answers)
    {
        var responses = new JsonObject();
        foreach (var (key, json) in answers)
        {
            responses[key] = JsonNode.Parse(json);
        }

        var reply = await client.UpdateRawAsync(taskId, responses);

        Assert.True(reply.Error is not null, $"Accepted: {responses.ToJsonString()}. {reply}");
        Assert.True(reply.Error.Code == -32602, $"Answer: {responses.ToJsonString()}. {reply}");
        Assert.StartsWith(
            $"Invalid answer to input request '{unfittingKey}'", reply.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(UnfittingValue, reply.Raw, StringComparison.Ordinal);
        Assert.Null(reply.Error.Data);
    }
}
