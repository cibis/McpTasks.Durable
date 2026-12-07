using System.Text.Json.Nodes;
using McpTasks.Conformance.Harness;
using Xunit;

#pragma warning disable CS1591 // The name of a test says what it requires.
#pragma warning disable CA1707 // Behaviour_Condition_Expected.

namespace McpTasks.Conformance;

// Rules of MCP 2026-07-28 and of the tasks extension that a server built with McpTasks must keep, also where
// the SDK is what keeps them (CNF-009). Every reply is also checked for undefined error codes (CNF-010).
public abstract partial class DurableTasksConformanceTests<TFixture>
{
    private const string UnimplementedRevision = "1900-01-01";

    // A revision before 2026-07-28 that the server implements.
    private const string EarlierRevision = "2025-11-25";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-062")]
    public async Task Discover_FromAnyClient_AdvertisesTheTasksExtension(bool declareTasks)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var reply = await client.SendAsync(McpConnection.Request(
            "server/discover", null, [], declareTasks: declareTasks, declareElicitation: false));

        var result = reply.RequireResult();
        Assert.Equal(200, reply.HttpStatus);
        Assert.Equal("complete", (string?)result["resultType"]);
        Assert.Contains(
            McpConnection.Revision, result["supportedVersions"]!.AsArray().Select(version => (string?)version));
        Assert.True(
            result["capabilities"]?["extensions"]?[McpConnection.TasksExtension] is JsonObject, reply.ToString());
    }

    [Theory]
    [InlineData("tasks/get")]
    [InlineData("tasks/update")]
    [InlineData("tasks/cancel")]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-063")]
    [Trait("Req", "PRO-068")]
    public async Task TaskMethod_WithoutTheTasksExtension_IsMissingCapabilityAndDoesNothing(string method)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);

        var parameters = TaskParameters(method, created.TaskId, input);

        var reply = await client.SendAsync(
            McpConnection.Request(method, created.TaskId, parameters, declareTasks: false));

        var error = reply.RequireError();
        Assert.Equal(-32021, error.Code);
        Assert.True(
            error.Data?["requiredCapabilities"]?["extensions"]?[McpConnection.TasksExtension] is not null,
            reply.ToString());
        Assert.Equal(400, reply.HttpStatus);
        await AssertStillWaitingAsync(client, created.TaskId, input, key);
    }

    [Theory]
    [InlineData("tasks/get", false)]
    [InlineData("tasks/update", false)]
    [InlineData("tasks/cancel", false)]
    [InlineData("tasks/get", true)]
    [InlineData("tasks/update", true)]
    [InlineData("tasks/cancel", true)]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-064")]
    [Trait("Req", "PRO-068")]
    public async Task TaskMethod_McpNameOtherThanTheTaskId_IsAHeaderMismatchAndDoesNothing(
        string method, bool missing)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);

        // The header is missing, or names another task than the body.
        var name = missing ? null : MissingTaskId();
        var reply = await client.SendAsync(
            McpConnection.Request(method, name, TaskParameters(method, created.TaskId, input)));

        AssertTransportError(reply, -32020, 400);
        await AssertStillWaitingAsync(client, created.TaskId, input, key);
    }

    [Theory]
    [InlineData("tasks/get")]
    [InlineData("tasks/update")]
    [InlineData("tasks/cancel")]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-061")]
    [Trait("Req", "PRO-068")]
    public async Task TaskMethod_WithoutTheVersionHeader_IsAHeaderMismatchAndDoesNothing(string method)
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var key = NewKey();
        var created = await client.CreateTaskAsync(ConformanceTools.Ask, key);
        var input = (await client.WaitForInputAsync(created.TaskId)).InputKey(key);
        var request = McpConnection.Request(method, created.TaskId, TaskParameters(method, created.TaskId, input));
        Assert.True(request.Headers.Remove(McpRequest.VersionHeader));

        var reply = await client.SendAsync(request);

        AssertTransportError(reply, -32020, 400);
        AssertEchoesTheRequestId(request, reply);
        await AssertStillWaitingAsync(client, created.TaskId, input, key);
    }

    [Theory]
    [InlineData("server/discover", McpRequest.VersionKey)]
    [InlineData("server/discover", McpRequest.CapabilitiesKey)]
    [InlineData("server/discover", "_meta")]
    [InlineData("tools/call", McpRequest.VersionKey)]
    [InlineData("tools/call", McpRequest.CapabilitiesKey)]
    [InlineData("tools/call", "_meta")]
    [InlineData("tasks/get", McpRequest.VersionKey)]
    [InlineData("tasks/get", McpRequest.CapabilitiesKey)]
    [InlineData("tasks/get", "_meta")]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-065")]
    [Trait("Req", "PRO-068")]
    public async Task Request_WithoutARequiredMetaKey_IsInvalidParamsWithStatus400(string method, string missing)
    {
        var client = (await StartAsync(maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var key = NewKey();
        var request = await RequestOfAsync(client, method, key);
        if (missing == "_meta")
        {
            Assert.True(request.Parameters.Remove(missing));
        }
        else
        {
            Assert.True(request.Meta.Remove(missing));
        }

        var reply = await client.SendAsync(request);

        AssertTransportError(reply, -32602, 400);
        await AssertNeverRanAsync(client, key);
    }

    [Theory]
    [InlineData("server/discover")]
    [InlineData("tools/call")]
    [InlineData("tasks/get")]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-066")]
    [Trait("Req", "PRO-068")]
    public async Task Request_ForAnUnimplementedRevision_IsUnsupportedProtocolVersion(string method)
    {
        var client = (await StartAsync(maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var key = NewKey();
        var request = await RequestOfAsync(client, method, key);
        request.Headers[McpRequest.VersionHeader] = UnimplementedRevision;
        request.Meta[McpRequest.VersionKey] = UnimplementedRevision;

        var reply = await client.SendAsync(request);

        var error = AssertTransportError(reply, -32022, 400);
        Assert.Equal(UnimplementedRevision, (string?)error.Data?["requested"]);
        var supported = Assert.IsType<JsonArray>(error.Data?["supported"]);
        Assert.Contains(McpConnection.Revision, supported.Select(version => (string?)version));
        await AssertNeverRanAsync(client, key);
    }

    [Theory]
    [InlineData(McpRequest.MethodHeader, "tools/list")]
    [InlineData(McpRequest.MethodHeader, null)]
    [InlineData(McpRequest.NameHeader, ConformanceTools.Block)]
    [InlineData(McpRequest.NameHeader, null)]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-064")]
    [Trait("Req", "PRO-068")]
    public async Task ToolCall_WithAHeaderThatDiffersOrIsMissing_IsAHeaderMismatch(string header, string? value)
    {
        var client = (await StartAsync(maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var key = NewKey();
        var request = await RequestOfAsync(client, "tools/call", key);
        if (value is null)
        {
            Assert.True(request.Headers.Remove(header));
        }
        else
        {
            request.Headers[header] = value;
        }

        var reply = await client.SendAsync(request);

        AssertTransportError(reply, -32020, 400);
        await AssertNeverRanAsync(client, key);
    }

    [Theory]
    [InlineData(EarlierRevision)]
    [InlineData("")]
    [InlineData(null)]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-061")]
    [Trait("Req", "PRO-068")]
    public async Task ToolCall_WithAVersionHeaderThatIsEarlierEmptyOrMissing_IsAHeaderMismatch(string? value)
    {
        var client = (await StartAsync(maxConcurrentTasks: 1)).Connect(Caller.Alice);
        var key = NewKey();
        var request = await RequestOfAsync(client, "tools/call", key);
        if (value is null)
        {
            Assert.True(request.Headers.Remove(McpRequest.VersionHeader));
        }
        else
        {
            request.Headers[McpRequest.VersionHeader] = value;
        }

        var reply = await client.SendAsync(request);

        AssertTransportError(reply, -32020, 400);
        AssertEchoesTheRequestId(request, reply);
        await AssertNeverRanAsync(client, key);
    }

    [Fact]
    [Trait("Req", "PRO-061")]
    public async Task Request_OfAnEarlierRevisionWithoutTheVersionHeader_IsStillServed()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);
        var request = McpConnection.Request("tools/list", null, []);
        // As such a client sends it: no revision in _meta and none of the headers of 2026-07-28.
        Assert.True(request.Parameters.Remove("_meta"));
        request.Headers.Clear();

        var reply = await client.SendAsync(request);

        var tools = Assert.IsType<JsonArray>(reply.RequireResult()["tools"]);
        Assert.Equal(200, reply.HttpStatus);
        Assert.Contains(ConformanceTools.Echo, tools.Select(tool => (string?)tool!["name"]));
    }

    [Fact]
    [Trait("Req", "CNF-009")]
    [Trait("Req", "PRO-067")]
    [Trait("Req", "PRO-068")]
    public async Task Request_ForAnUnknownMethod_IsMethodNotFoundWithStatus404()
    {
        var client = (await StartAsync()).Connect(Caller.Alice);

        var reply = await client.SendAsync(McpConnection.Request("conformance/no-such-method", null, []));

        AssertTransportError(reply, -32601, 404);
    }

    // The parameters of a tasks/* request that would change the task if it were accepted.
    private static JsonObject TaskParameters(string method, string taskId, string inputKey)
    {
        var parameters = new JsonObject { ["taskId"] = taskId };
        if (method == "tasks/update")
        {
            parameters["inputResponses"] = new JsonObject { [inputKey] = JsonNode.Parse(Accepted("refused")) };
        }

        return parameters;
    }

    // A well-formed request of the method; a tool call runs under the key.
    private static async Task<McpRequest> RequestOfAsync(McpConnection client, string method, string key)
    {
        switch (method)
        {
            case "tools/call":
                var call = new JsonObject
                {
                    ["name"] = ConformanceTools.Echo,
                    ["arguments"] = new JsonObject { ["key"] = key },
                };
                return McpConnection.Request(method, ConformanceTools.Echo, call);
            case "tasks/get":
                var task = await client.CreateTaskAsync(ConformanceTools.Echo, NewKey());
                await client.WaitForStatusAsync(task.TaskId, TaskView.Completed);
                return McpConnection.Request(method, task.TaskId, new JsonObject { ["taskId"] = task.TaskId });
            default:
                return McpConnection.Request(method, null, []);
        }
    }

    private static McpError AssertTransportError(McpReply reply, int code, int httpStatus)
    {
        var error = reply.RequireError();
        Assert.True(error.Code == code && reply.HttpStatus == httpStatus, $"Expected {code}, HTTP {httpStatus}. {reply}");
        return error;
    }

    private static void AssertEchoesTheRequestId(McpRequest request, McpReply reply) =>
        Assert.True(
            JsonNode.DeepEquals(request.Body["id"], JsonNode.Parse(reply.Raw)?["id"]),
            $"Expected the id {request.Body["id"]}. {reply}");

    // Neither answered nor cancelled.
    private async Task AssertStillWaitingAsync(McpConnection client, string taskId, string inputKey, string key)
    {
        var task = await client.ReadAsync(taskId);

        Assert.Equal(TaskView.InputRequired, task.Status);
        Assert.Equal([inputKey], task.InputRequests!.Select(request => request.Key));
        Assert.Empty(Assert.Single(Probe.Runs(key)).Answers);
    }
}
