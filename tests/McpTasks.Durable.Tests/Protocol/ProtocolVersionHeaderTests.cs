using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>The <c>MCP-Protocol-Version</c> check on the endpoints of the SDK's <c>MapMcp</c>, over HTTP.</summary>
public sealed class ProtocolVersionHeaderTests
{
    private const string Current = McpTestConnection.CurrentVersion;
    private const string TaskId = "0123456789abcdef0123456789abcdef";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "PRO-061")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2024-11-05")]
    [InlineData("2025-03-26")]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public async Task ToolsCall_WithoutTheHeaderOrWithAnOlderRevision_IsAHeaderMismatchAndRunsNothing(
        string? header)
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(Request("tools/call", Current, 7), header);

        AssertRefused(server, response, 7);
    }

    [Theory]
    [Trait("Req", "PRO-061")]
    [InlineData("tasks/get", null)]
    [InlineData("tasks/get", "2025-11-25")]
    [InlineData("tasks/update", null)]
    [InlineData("tasks/cancel", null)]
    public async Task TaskMethod_WithoutTheHeaderOrWithAnOlderRevision_IsAHeaderMismatchAndRunsNothing(
        string method, string? header)
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(Request(method, Current, "request-a"), header);

        AssertRefused(server, response, "request-a");
    }

    [Theory]
    [Trait("Req", "PRO-061")]
    [InlineData(null)]
    [InlineData("2025-11-25")]
    public async Task ToolsCall_NamingALaterRevision_IsAHeaderMismatchAndRunsNothing(string? header)
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(Request("tools/call", "2027-01-01", 8), header);

        AssertRefused(server, response, 8);
    }

    [Theory]
    [Trait("Req", "PRO-061")]
    [InlineData(null)]
    [InlineData("2025-11-25")]
    public async Task ToolsCall_WithABodyInTheCharsetOfItsContentType_IsAHeaderMismatch(string? header)
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(Request("tools/call", Current, 9), header, Encoding.Unicode);

        AssertRefused(server, response, 9);
    }

    [Fact]
    [Trait("Req", "PRO-061")]
    [Trait("Req", "PRO-066")]
    public async Task ToolsCall_WithARevisionTheServerDoesNotImplement_IsRefusedAsUnsupported()
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(Request("tools/call", Current, 10), "2020-01-01");

        Assert.True(response.Status == HttpStatusCode.BadRequest, response.ToString());
        Assert.Contains("-32022", response.Body, StringComparison.Ordinal);
        AssertNothingRan(server);
    }

    [Theory]
    [Trait("Req", "PRO-061")]
    [InlineData(null, null)]
    [InlineData(null, "2025-06-18")]
    [InlineData(null, "2025-11-25")]
    [InlineData("2025-11-25", null)]
    [InlineData("2025-11-25", "2025-11-25")]
    public async Task ToolsList_OfAnEarlierRevision_IsServed(string? meta, string? header)
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(Request("tools/list", meta, 11), header);

        Assert.True(response.Status == HttpStatusCode.OK, response.ToString());
        Assert.Contains($"\"{ProtocolHarness.ToolName}\"", response.Body, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Req", "PRO-061")]
    [Trait("Req", "PRO-012")]
    [InlineData(null, null)]
    [InlineData(null, "2025-11-25")]
    [InlineData("2025-11-25", null)]
    [InlineData("2025-11-25", "2025-11-25")]
    public async Task ToolsCall_OfAnEarlierRevision_IsAnsweredAsAClientWithoutTheExtension(
        string? meta, string? header)
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(Request("tools/call", meta, 12), header);

        Assert.Contains("-32021", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("-32020", response.Body, StringComparison.Ordinal);
        Assert.Empty(server.Harness.Enqueued);
    }

    [Fact]
    [Trait("Req", "PRO-061")]
    public async Task Notification_WithoutTheHeader_IsAccepted()
    {
        await using var server = await VersionServer.StartAsync();
        var notification = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/initialized",
            ["params"] = new JsonObject { ["_meta"] = McpTestConnection.Meta() },
        };

        var response = await server.PostAsync(notification, header: null);

        Assert.True(response.Status == HttpStatusCode.Accepted, response.ToString());
    }

    [Fact]
    [Trait("Req", "PRO-061")]
    public async Task BodyThatIsNoJsonRpcMessage_WithoutTheHeader_GetsTheSdksInvalidRequest()
    {
        await using var server = await VersionServer.StartAsync();
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["params"] = new JsonObject { ["_meta"] = McpTestConnection.Meta() },
        };

        var response = await server.PostAsync(body, header: null);

        Assert.Contains("-32600", response.Body, StringComparison.Ordinal);
        AssertNothingRan(server);
    }

    [Theory]
    [Trait("Req", "PRO-061")]
    [InlineData(null)]
    [InlineData("2025-11-25")]
    public async Task RequestTheHostsAuthorizationRefuses_IsRefusedByIt(string? header)
    {
        await using var server = await VersionServer.StartAsync(authorize: true);

        var response = await server.PostAsync(Request("tools/call", Current, 13), header);

        Assert.True(response.Status == HttpStatusCode.Unauthorized, response.ToString());
        AssertNothingRan(server);
    }

    [Theory]
    [Trait("Req", "PRO-061")]
    [Trait("Req", "PRO-060")]
    [InlineData(null)]
    [InlineData("2025-11-25")]
    public async Task RequestWithARefusedOrigin_Gets403(string? header)
    {
        await using var server = await VersionServer.StartAsync();

        var response = await server.PostAsync(
            Request("tools/call", Current, 14), header, origin: "https://evil.example");

        Assert.True(response.Status == HttpStatusCode.Forbidden, response.ToString());
        Assert.Empty(response.Body);
        AssertNothingRan(server);
    }

    /// <summary>A request of <paramref name="method"/>; without a revision it has no <c>_meta</c>.</summary>
    private static JsonObject Request(string method, string? revision, JsonNode id)
    {
        var parameters = method switch
        {
            "tools/call" => new JsonObject
            {
                ["name"] = ProtocolHarness.ToolName,
                ["arguments"] = new JsonObject(),
            },
            "tasks/update" => new JsonObject { ["taskId"] = TaskId, ["inputResponses"] = new JsonObject() },
            "tools/list" => new JsonObject(),
            _ => new JsonObject { ["taskId"] = TaskId },
        };
        if (revision is not null)
        {
            parameters["_meta"] = McpTestConnection.Meta(version: revision);
        }

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        };
    }

    private static void AssertRefused(VersionServer server, Reply response, JsonNode id)
    {
        Assert.True(response.Status == HttpStatusCode.BadRequest, response.ToString());
        var reply = JsonNode.Parse(response.Body)!.AsObject();
        Assert.Equal(-32020, reply["error"]!["code"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(id, reply["id"]), response.ToString());
        AssertNothingRan(server);
    }

    private static void AssertNothingRan(VersionServer server)
    {
        Assert.Empty(server.Harness.Enqueued);
        Assert.Empty(server.Harness.DatabaseCalls);
        Assert.Empty(server.Harness.Log.Of(Calls.ResolveOwner));
        Assert.Equal(0, server.Harness.ToolRuns);
    }

    private sealed record Reply(HttpStatusCode Status, string Body);

    /// <summary>Authenticates nobody.</summary>
    private sealed class NobodyHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }

    /// <summary>A stateless web host on Kestrel with Protocol over the harness's fakes.</summary>
    private sealed class VersionServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _address;
        private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(20) };

        private VersionServer(ProtocolHarness harness, WebApplication app, string address)
        {
            Harness = harness;
            _app = app;
            _address = address;
        }

        public ProtocolHarness Harness { get; }

        public static async Task<VersionServer> StartAsync(bool authorize = false)
        {
            var harness = new ProtocolHarness();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            foreach (var descriptor in harness.Descriptors)
            {
                ((ICollection<ServiceDescriptor>)builder.Services).Add(descriptor);
            }

            builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true);
            if (authorize)
            {
                builder.Services.AddAuthentication("none")
                    .AddScheme<AuthenticationSchemeOptions, NobodyHandler>("none", null);
                builder.Services.AddAuthorization();
            }

            var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            var endpoints = app.MapMcp();
            if (authorize)
            {
                endpoints.RequireAuthorization();
            }

            await app.StartAsync(Token);
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.First();
            return new VersionServer(harness, app, address);
        }

        /// <summary>
        /// Posts one message with the <c>Mcp-Method</c> and <c>Mcp-Name</c> headers that fit it, and
        /// the version header only when one is given.
        /// </summary>
        public async Task<Reply> PostAsync(
            JsonObject message, string? header, Encoding? encoding = null, string? origin = null)
        {
            encoding ??= Encoding.UTF8;
            var content = new ByteArrayContent(encoding.GetBytes(message.ToJsonString()));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = encoding.WebName };
            using var request = new HttpRequestMessage(HttpMethod.Post, _address) { Content = content };
            request.Headers.Add("Accept", "application/json, text/event-stream");
            if (header is not null)
            {
                Assert.True(request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", header));
            }

            if (message["method"]?.GetValue<string>() is { } method)
            {
                request.Headers.Add("Mcp-Method", method);
            }

            if ((message["params"]?["name"] ?? message["params"]?["taskId"])?.GetValue<string>() is { } name)
            {
                request.Headers.Add("Mcp-Name", name);
            }

            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            using var response = await _client.SendAsync(request, Token);
            return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(Token));
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync(Token);
            await _app.DisposeAsync();
            await Harness.DisposeAsync();
        }
    }
}
