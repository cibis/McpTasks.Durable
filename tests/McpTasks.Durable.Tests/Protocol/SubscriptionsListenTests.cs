using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary><c>subscriptions/listen</c> asking for task notifications (PRO-070).</summary>
public sealed class SubscriptionsListenTests
{
    private const string Method = "subscriptions/listen";

    private const string Acknowledged = "notifications/subscriptions/acknowledged";

    private static JsonObject Parameters(string? notifications, JsonObject meta)
    {
        var parameters = new JsonObject { ["_meta"] = meta };
        if (notifications is not null)
        {
            parameters["notifications"] = JsonNode.Parse(notifications);
        }

        return parameters;
    }

    /// <summary>
    /// What a client sees first: the acknowledgement, or the reply that ends the request. The request
    /// itself may stay open.
    /// </summary>
    private static async Task<string> FirstOutcomeAsync(McpTestConnection connection, JsonObject parameters)
    {
        var call = connection.SendAsync(Method, parameters);
        await ProtocolHarness.UntilAsync(
            () => call.IsCompleted || connection.Notifications.Count > 0, "an answer to " + Method);
        if (connection.Notifications.Count > 0)
        {
            return connection.Notifications[0]["method"]!.GetValue<string>();
        }

        var reply = await call;
        return reply.Error is { } error ? $"error {error["code"]}" : "result";
    }

    [Theory]
    [Trait("Req", "PRO-070")]
    [InlineData("""{"taskIds":["0123456789abcdef0123456789abcdef"]}""")]
    [InlineData("""{"taskIds":["unknown","another"],"toolsListChanged":true}""")]
    // Present, not null and not an empty array.
    [InlineData("""{"taskIds":"abc"}""")]
    public async Task Listen_ForTasksWithoutTheExtension_IsRejectedBeforeAnyAcknowledgement(string notifications)
    {
        await using var harness = new ProtocolHarness();

        var reply = await harness.Connection
            .SendAsync(Method, Parameters(notifications, McpTestConnection.Meta(tasks: false)));

        Assert.Equal(-32021, reply.Code);
        Assert.Contains(
            McpTestConnection.TasksExtension,
            reply.Data!["requiredCapabilities"]!.ToJsonString(),
            StringComparison.Ordinal);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(harness.Connection.Notifications);
        Assert.Empty(harness.DatabaseCalls);
    }

    [Theory]
    [Trait("Req", "PRO-070")]
    [InlineData(null, false)]
    [InlineData("{}", false)]
    [InlineData("""{"toolsListChanged":true}""", false)]
    [InlineData("""{"taskIds":[]}""", false)]
    [InlineData("""{"taskIds":null}""", false)]
    [InlineData("""{"taskIds":["0123456789abcdef0123456789abcdef"]}""", true)]
    [InlineData("""{"toolsListChanged":true}""", true)]
    public async Task Listen_Otherwise_IsAnsweredAsTheSdkAnswersIt(string? notifications, bool extension)
    {
        await using var harness = new ProtocolHarness();
        // The same server without the library.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMcpServer().WithTools([harness.CreateTool(ProtocolHarness.ToolName)]);
        await using var plain = services.BuildServiceProvider();
        await using var sdk = McpTestConnection.Open(
            plain, plain.GetRequiredService<IOptions<McpServerOptions>>().Value);

        var expected = await FirstOutcomeAsync(
            sdk, Parameters(notifications, McpTestConnection.Meta(extension)));
        var actual = await FirstOutcomeAsync(
            harness.Connection, Parameters(notifications, McpTestConnection.Meta(extension)));

        Assert.Equal(expected, actual);
        Assert.NotEqual("error -32021", actual);
    }

    [Fact]
    [Trait("Req", "PRO-070")]
    public async Task Listen_UnderAnOlderRevision_IsAnsweredAsTheSdkAnswersIt()
    {
        await using var harness = new ProtocolHarness();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMcpServer().WithTools([harness.CreateTool(ProtocolHarness.ToolName)]);
        await using var plain = services.BuildServiceProvider();
        await using var sdk = McpTestConnection.Open(
            plain, plain.GetRequiredService<IOptions<McpServerOptions>>().Value);
        await sdk.InitializeOldClientAsync();
        await harness.Connection.InitializeOldClientAsync();
        static JsonObject OldParameters() => new()
        {
            ["notifications"] = new JsonObject { ["taskIds"] = new JsonArray("abc") },
        };

        var expected = await FirstOutcomeAsync(sdk, OldParameters());
        var actual = await FirstOutcomeAsync(harness.Connection, OldParameters());

        Assert.Equal(expected, actual);
        Assert.NotEqual("error -32021", actual);
    }

    [Fact]
    [Trait("Req", "PRO-070")]
    public async Task Listen_ForTasksOverHttpWithoutTheExtension_HasStatus400()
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

        using var client = new HttpClient { Timeout = ProtocolHarness.RealLimit };
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = Method,
            ["params"] = Parameters("""{"taskIds":["abc"]}""", McpTestConnection.Meta(tasks: false)),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", McpTestConnection.CurrentVersion);
        request.Headers.Add("Mcp-Method", Method);

        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        await app.StopAsync(cancellationToken);

        Assert.Contains("-32021", content, StringComparison.Ordinal);
        Assert.DoesNotContain(Acknowledged, content, StringComparison.Ordinal);
    }
}
