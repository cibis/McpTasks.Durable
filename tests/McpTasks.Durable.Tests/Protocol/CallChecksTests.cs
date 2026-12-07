using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace McpTasks.Durable.Tests.Protocol;

public sealed class CallChecksTests
{
    private static void AssertNothingStored(ProtocolHarness harness)
    {
        Assert.Empty(harness.Enqueued);
        Assert.Equal(0, harness.ToolRuns);
    }

    private static void AssertMissingCapability(McpReply reply)
    {
        Assert.Equal(-32021, reply.Code);
        var required = reply.Data!["requiredCapabilities"]!.ToJsonString();
        Assert.Contains(McpTestConnection.TasksExtension, required, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "PRO-012")]
    public async Task ToolsCall_ClientWithoutTheTasksExtension_IsRejected()
    {
        await using var harness = new ProtocolHarness();

        var reply = await harness.CallToolAsync(meta: McpTestConnection.Meta(tasks: false));

        AssertMissingCapability(reply);
        AssertNothingStored(harness);
    }

    [Fact]
    [Trait("Req", "PRO-012")]
    public async Task ToolsCall_ClientOfAnOlderRevision_IsRejected()
    {
        await using var harness = new ProtocolHarness();
        await harness.Connection.InitializeOldClientAsync();

        var reply = await harness.Connection.SendAsync(
            "tools/call",
            new JsonObject { ["name"] = ProtocolHarness.ToolName, ["arguments"] = new JsonObject() });

        AssertMissingCapability(reply);
        AssertNothingStored(harness);
    }

    [Theory]
    [Trait("Req", "PRO-012")]
    [InlineData(false, HttpStatusCode.BadRequest)]
    [InlineData(true, HttpStatusCode.OK)]
    public async Task ToolsCall_OverHttp_HasStatus400OnlyWithoutTheExtension(bool tasks, HttpStatusCode status)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var harness = new ProtocolHarness();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        foreach (var descriptor in harness.Descriptors)
        {
            ((ICollection<ServiceDescriptor>)builder.Services).Add(descriptor);
        }

        builder.Services.AddMcpServer().WithHttpTransport();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.MapMcp();
        await app.StartAsync(cancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.First();

        using var client = new HttpClient();
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = ProtocolHarness.ToolName,
                ["arguments"] = new JsonObject(),
                ["_meta"] = McpTestConnection.Meta(tasks),
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", McpTestConnection.CurrentVersion);
        request.Headers.Add("Mcp-Method", "tools/call");
        request.Headers.Add("Mcp-Name", ProtocolHarness.ToolName);

        using var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        await app.StopAsync(cancellationToken);

        Assert.True(status == response.StatusCode, $"{(int)response.StatusCode}: {content}");
        Assert.Contains(tasks ? "taskId" : "-32021", content, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "PRO-013")]
    public async Task ToolsCall_UnknownTool_IsInvalidParamsAndStoresNothing()
    {
        await using var harness = new ProtocolHarness();

        var reply = await harness.CallToolAsync("no-such-tool");

        Assert.Equal(-32602, reply.Code);
        AssertNothingStored(harness);
        Assert.Empty(harness.DatabaseCalls);
    }

    [Fact]
    [Trait("Req", "PRO-012")]
    [Trait("Req", "PRO-013")]
    public async Task Checks_NoExtensionAndUnknownTool_ReportsTheExtensionFirst()
    {
        await using var harness = new ProtocolHarness();
        harness.State.Fence();

        var reply = await harness.CallToolAsync("no-such-tool", meta: McpTestConnection.Meta(tasks: false));

        AssertMissingCapability(reply);
    }

    [Fact]
    [Trait("Req", "PRO-013")]
    [Trait("Req", "PRO-008")]
    public async Task Checks_UnknownToolOnAFencedInstance_ReportsTheToolFirst()
    {
        await using var harness = new ProtocolHarness();
        harness.State.Fence();

        var reply = await harness.CallToolAsync("no-such-tool");

        Assert.Equal(-32602, reply.Code);
    }

    [Fact]
    [Trait("Req", "PRO-008")]
    [Trait("Req", "PRO-015")]
    public async Task Checks_FencedInstance_RefusesBeforeTheOwnerResolver()
    {
        await using var harness = new ProtocolHarness();
        harness.State.Fence();
        harness.Owners.OnResolve = _ => throw new McpProtocolException("no", McpErrorCode.InvalidRequest);

        var reply = await harness.CallToolAsync();

        Assert.Equal("fenced", reply.Data!["reason"]!.GetValue<string>());
        Assert.Equal(0, harness.Log.Count(Calls.ResolveOwner));
    }

    [Theory]
    [Trait("Req", "PRO-015")]
    [InlineData("tools/call")]
    [InlineData("tasks/get")]
    [InlineData("tasks/update")]
    [InlineData("tasks/cancel")]
    public async Task OwnerResolver_ProtocolError_ReachesTheClientUnchanged(string method)
    {
        await using var harness = new ProtocolHarness();
        harness.Statements.OnCountQueued = (_, _) => 100;
        harness.Owners.OnResolve = _ =>
            throw new McpProtocolException("tenant unknown", McpErrorCode.InvalidRequest);

        var reply = await SendAsync(harness, method);

        Assert.Equal(-32600, reply.Code);
        Assert.Equal("tenant unknown", reply.Message);
        Assert.Empty(harness.DatabaseCalls);
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Theory]
    [Trait("Req", "PRO-015")]
    [InlineData("tools/call")]
    [InlineData("tasks/get")]
    [InlineData("tasks/update")]
    [InlineData("tasks/cancel")]
    public async Task OwnerResolver_OtherFailure_IsAnInternalErrorWithoutDetails(string method)
    {
        await using var harness = new ProtocolHarness();
        harness.Owners.OnResolve = _ => throw new InvalidOperationException("secret-detail");

        var reply = await SendAsync(harness, method);

        Assert.Equal(-32603, reply.Code);
        Assert.DoesNotContain("secret-detail", reply.Failure.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            nameof(InvalidOperationException), reply.Failure.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(reply.Data?["retryAfterSeconds"]);
        Assert.Empty(harness.DatabaseCalls);
    }

    [Theory]
    [Trait("Req", "PRO-015")]
    [InlineData("tools/call")]
    [InlineData("tasks/get")]
    [InlineData("tasks/update")]
    [InlineData("tasks/cancel")]
    public async Task Request_DatabaseFailure_IsAnInternalErrorWithoutDetails(string method)
    {
        await using var harness = new ProtocolHarness();
        var taskId = Guid.NewGuid();
        Snapshots.PutWaiting(harness, taskId, Guid.NewGuid());
        if (method is "tasks/get")
        {
            harness.Reader.Failure = new FakeDbException("secret-detail");
        }

        harness.Provider.OnEnqueue = _ => throw new FakeDbException("secret-detail");
        harness.Provider.OnMove = (_, _) => throw new FakeDbException("secret-detail");
        harness.Provider.OnWriteAnswer = _ => throw new FakeDbException("secret-detail");

        var reply = await SendAsync(harness, method, taskId);

        Assert.Equal(-32603, reply.Code);
        Assert.Null(reply.Result);
        Assert.DoesNotContain("secret-detail", reply.Failure.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(0, harness.ToolRuns);
    }

    private static Task<McpReply> SendAsync(ProtocolHarness harness, string method, Guid? taskId = null)
    {
        var id = (taskId ?? Guid.NewGuid()).ToString("N");
        return method switch
        {
            "tools/call" => harness.CallToolAsync(),
            "tasks/get" => harness.GetAsync(id),
            "tasks/update" => harness.UpdateAsync(
                id,
                new JsonObject { [Guid.NewGuid().ToString("N")] = new JsonObject { ["action"] = "accept" } }),
            _ => harness.CancelAsync(id),
        };
    }

    [Fact]
    [Trait("Req", "PRO-057")]
    public async Task ToolCatalog_ServerTools_AreTheNamesInTheToolCollection()
    {
        await using var harness = new ProtocolHarness(
            beforeProtocol: builder => builder.WithCallToolHandler(
                (_, _) => ValueTask.FromResult(ProtocolHarness.TextResult("custom"))),
            afterProtocol: builder => builder.WithTools([McpTool("second")]));

        var catalog = harness.Services
            .GetRequiredService<McpTasks.Durable.ControlPlane.Contracts.ITaskToolCatalog>();

        Assert.Equal(["second", ProtocolHarness.ToolName], catalog.ToolNames.Order(StringComparer.Ordinal));
        _ = (await harness.CallToolAsync("second")).Success;
        Assert.Equal("second", Assert.Single(harness.Enqueued).ToolName);
        var unknown = await harness.CallToolAsync("served-by-the-handler");
        Assert.Equal(-32602, unknown.Code);
    }

    [Fact]
    [Trait("Req", "PRO-057")]
    public async Task ToolCatalog_SessionOptionsChanged_StaysTheSame()
    {
        await using var harness = new ProtocolHarness();
        var catalog = harness.Services
            .GetRequiredService<McpTasks.Durable.ControlPlane.Contracts.ITaskToolCatalog>();
        _ = catalog.ToolNames;

        var session = harness.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptionsFactory<ModelContextProtocol.Server.McpServerOptions>>()
            .Create(Microsoft.Extensions.Options.Options.DefaultName);
        session.ToolCollection!.Add(harness.CreateTool("session-only"));
        session.ToolCollection.Remove(session.ToolCollection[ProtocolHarness.ToolName]);

        Assert.Equal([ProtocolHarness.ToolName], catalog.ToolNames);
    }

    private static ModelContextProtocol.Server.McpServerTool McpTool(string name) =>
        ModelContextProtocol.Server.McpServerTool.Create(
            () => ProtocolHarness.TextResult(name),
            new ModelContextProtocol.Server.McpServerToolCreateOptions { Name = name });
}
