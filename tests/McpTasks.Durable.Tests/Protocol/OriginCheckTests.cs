using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using McpTasks.Durable.Protocol.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;

namespace McpTasks.Durable.Tests.Protocol;

#pragma warning disable MCP9004 // The legacy SSE routes are obsolete in the SDK and still part of MapMcp.

/// <summary>The <c>Origin</c> check on the endpoints of the SDK's <c>MapMcp</c>, over HTTP.</summary>
public sealed class OriginCheckTests
{
    private const string Allowed = "https://app.example";
    private const string AlsoAllowed = "http://localhost:5173";
    private const string Foreign = "https://evil.example";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData(null)]
    [InlineData(Allowed)]
    [InlineData(AlsoAllowed)]
    [InlineData("HTTPS://APP.Example")]
    public async Task Request_WithoutAnOriginOrWithAnAllowedOne_Passes(string? origin)
    {
        await using var server = await McpWebServer.StartAsync([Allowed, AlsoAllowed]);

        var response = await server.CallToolAsync("/", origin is null ? [] : [origin]);

        Assert.True(response.Status == 200, $"{response.Status}: {response.Body}");
        Assert.Contains("taskId", response.Body, StringComparison.Ordinal);
        Assert.Single(server.Harness.Enqueued);
    }

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData(Foreign)]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("https://app.example/")]
    [InlineData("https://app.example.evil.example")]
    [InlineData("https://sub.app.example")]
    [InlineData("http://app.example")]
    [InlineData("https://app.example:444")]
    [InlineData("https://app.example, https://app.example")]
    [InlineData("https://app.example https://evil.example")]
    public async Task Request_WithAnotherOrigin_Gets403AndRunsNothingOfMcp(string origin)
    {
        await using var server = await McpWebServer.StartAsync([Allowed]);

        var response = await server.CallToolAsync("/", [origin]);

        AssertRefused(server, response);
    }

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData(Allowed, Allowed)]
    [InlineData(Allowed, AlsoAllowed)]
    [InlineData(Allowed, Foreign)]
    [InlineData(Foreign, Allowed)]
    [InlineData(Allowed, "")]
    public async Task Request_WithARepeatedOriginHeader_Gets403(string first, string second)
    {
        await using var server = await McpWebServer.StartAsync([Allowed, AlsoAllowed]);

        var response = await server.CallToolAsync("/", [first, second]);

        AssertRefused(server, response);
    }

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData("*", Foreign)]
    [InlineData("https://*.example", "https://app.example")]
    public async Task Request_MatchingOnlyAsAWildcard_Gets403(string allowed, string origin)
    {
        await using var server = await McpWebServer.StartAsync([allowed]);

        var response = await server.CallToolAsync("/", [origin]);

        AssertRefused(server, response);
    }

    [Fact]
    [Trait("Req", "PRO-060")]
    public async Task AllowedOrigins_NothingConfigured_IsEmptyAndRefusesEveryOrigin()
    {
        await using var server = await McpWebServer.StartAsync(allowed: null);

        Assert.Empty(server.Services.GetRequiredService<IOptions<OriginCheckOptions>>().Value.AllowedOrigins);
        AssertRefused(server, await server.CallToolAsync("/", [Allowed]));
        Assert.Equal(200, (await server.CallToolAsync("/", [])).Status);
    }

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MappedUnderARouteGroupWithAFilter_IsChecked(bool pattern)
    {
        var filtered = 0;
        await using var server = await McpWebServer.StartAsync(
            [Allowed],
            map: app =>
            {
                var group = app.MapGroup("/agents");
                group.AddEndpointFilter(async (context, next) =>
                {
                    Interlocked.Increment(ref filtered);
                    return await next(context);
                });
                group.MapMcp(pattern ? "/mcp" : string.Empty);
            });
        var path = pattern ? "/agents/mcp" : "/agents";

        AssertRefused(server, await server.CallToolAsync(path, [Foreign]));
        var passed = await server.CallToolAsync(path, [Allowed]);

        Assert.True(passed.Status == 200, $"{passed.Status}: {passed.Body}");
        Assert.True(Volatile.Read(ref filtered) > 0, "The host's filter did not run for the allowed request.");
        Assert.Single(server.Harness.Enqueued);
    }

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData(Foreign, 403)]
    [InlineData("null", 403)]
    // The host's authorization still applies to what passes.
    [InlineData(Allowed, 401)]
    [InlineData(null, 401)]
    public async Task MappedWithAnAuthorizationRequirement_ForeignOriginStillGets403(string? origin, int status)
    {
        await using var server = await McpWebServer.StartAsync(
            [Allowed],
            services: services =>
            {
                services.AddAuthentication("none")
                    .AddScheme<AuthenticationSchemeOptions, NobodyHandler>("none", null);
                services.AddAuthorization();
            },
            map: app => app.MapMcp().RequireAuthorization());

        var response = await server.CallToolAsync("/", origin is null ? [] : [origin]);

        Assert.True(response.Status == status, $"{response.Status}: {response.Body}");
        Assert.Empty(server.Harness.Enqueued);
    }

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData("POST", "/")]
    [InlineData("GET", "/")]
    [InlineData("DELETE", "/")]
    [InlineData("GET", "/sse")]
    [InlineData("POST", "/message?sessionId=none")]
    public async Task StatefulAndLegacySseRoutes_AreChecked(string method, string path)
    {
        await using var server = await McpWebServer.StartAsync(
            [Allowed],
            transport: options =>
            {
                options.Stateless = false;
                options.EnableLegacySse = true;
            });

        var refused = await server.SendAsync(method, path, [Foreign]);
        var without = await server.SendAsync(method, path, [], headersOnly: true);
        var allowed = await server.SendAsync(method, path, [Allowed], headersOnly: true);

        Assert.True(refused.Status == 403, $"{refused.Status}: {refused.Body}");
        Assert.Empty(refused.Body);
        // An allowed origin is answered as no origin is, by whatever the endpoint answers.
        Assert.NotEqual(403, without.Status);
        Assert.Equal(without.Status, allowed.Status);
    }

    [Fact]
    [Trait("Req", "PRO-060")]
    public async Task GetInStatelessMode_KeepsRoutingsAnswer()
    {
        await using var server = await McpWebServer.StartAsync(
            [Allowed], transport: options => options.Stateless = true);

        var without = await server.SendAsync("GET", "/", [], headersOnly: true);
        var foreign = await server.SendAsync("GET", "/", [Foreign], headersOnly: true);

        Assert.NotEqual(403, without.Status);
        Assert.Equal(without.Status, foreign.Status);
    }

    [Theory]
    [Trait("Req", "PRO-060")]
    [InlineData("/health")]
    [InlineData("/agents/other")]
    [InlineData("/no-such-path")]
    public async Task OtherEndpointsOfTheHost_AreNotAffected(string path)
    {
        await using var server = await McpWebServer.StartAsync(
            [Allowed],
            map: app =>
            {
                app.MapGet("/health", () => "healthy");
                var group = app.MapGroup("/agents");
                group.MapGet("/other", () => "other");
                group.MapMcp("/mcp");
            });

        var without = await server.SendAsync("GET", path, []);
        var foreign = await server.SendAsync("GET", path, [Foreign]);

        Assert.Equal(path == "/no-such-path" ? 404 : 200, foreign.Status);
        Assert.Equal(without.Status, foreign.Status);
    }

    private static void AssertRefused(McpWebServer server, HttpReply response)
    {
        Assert.True(response.Status == 403, $"{response.Status}: {response.Body}");
        Assert.Empty(response.Body);
        Assert.Empty(server.Harness.Enqueued);
        Assert.Empty(server.Harness.DatabaseCalls);
        Assert.Empty(server.Harness.Log.Of(Calls.ResolveOwner));
    }

    private sealed record HttpReply(int Status, string Body);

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

    /// <summary>
    /// A web host on Kestrel with Protocol over the harness's fakes. Requests are written to the
    /// socket as text, so that a test controls the header lines.
    /// </summary>
    private sealed class McpWebServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _address;

        private McpWebServer(ProtocolHarness harness, WebApplication app, Uri address)
        {
            Harness = harness;
            _app = app;
            _address = address;
        }

        public ProtocolHarness Harness { get; }

        public IServiceProvider Services => _app.Services;

        public static async Task<McpWebServer> StartAsync(
            string[]? allowed,
            Action<IServiceCollection>? services = null,
            Action<WebApplication>? map = null,
            Action<HttpServerTransportOptions>? transport = null)
        {
            var harness = new ProtocolHarness(services: collection =>
            {
                if (allowed is not null)
                {
                    collection.Configure<OriginCheckOptions>(options =>
                    {
                        foreach (var origin in allowed)
                        {
                            options.AllowedOrigins.Add(origin);
                        }
                    });
                }
            });
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            foreach (var descriptor in harness.Descriptors)
            {
                ((ICollection<ServiceDescriptor>)builder.Services).Add(descriptor);
            }

            builder.Services.AddMcpServer().WithHttpTransport(options => transport?.Invoke(options));
            services?.Invoke(builder.Services);
            var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            if (map is null)
            {
                app.MapMcp();
            }
            else
            {
                map(app);
            }

            await app.StartAsync(Token);
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.First();
            return new McpWebServer(harness, app, new Uri(address));
        }

        public Task<HttpReply> CallToolAsync(string path, string[] origins) =>
            SendAsync("POST", path, origins);

        /// <summary>
        /// Sends one request, a <c>tools/call</c> if it is a POST, with one <c>Origin</c> header line
        /// per value. With <paramref name="headersOnly"/> it does not wait for a body that may stream.
        /// </summary>
        public async Task<HttpReply> SendAsync(
            string method, string path, string[] origins, bool headersOnly = false)
        {
            var body = method == "POST"
                ? new System.Text.Json.Nodes.JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = "tools/call",
                    ["params"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["name"] = ProtocolHarness.ToolName,
                        ["arguments"] = new System.Text.Json.Nodes.JsonObject(),
                        ["_meta"] = McpTestConnection.Meta(),
                    },
                }.ToJsonString()
                : string.Empty;
            var request = new StringBuilder()
                .Append(CultureInfo.InvariantCulture, $"{method} {path} HTTP/1.1\r\n")
                .Append(CultureInfo.InvariantCulture, $"Host: {_address.Authority}\r\n")
                .Append("Connection: close\r\n")
                .Append("Accept: application/json, text/event-stream\r\n")
                .Append("Content-Type: application/json\r\n")
                .Append(CultureInfo.InvariantCulture, $"MCP-Protocol-Version: {McpTestConnection.CurrentVersion}\r\n")
                .Append("Mcp-Method: tools/call\r\n")
                .Append(CultureInfo.InvariantCulture, $"Mcp-Name: {ProtocolHarness.ToolName}\r\n")
                .Append(CultureInfo.InvariantCulture, $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n");
            foreach (var origin in origins)
            {
                request.Append(CultureInfo.InvariantCulture, $"Origin: {origin}\r\n");
            }

            request.Append("\r\n").Append(body);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            using var client = new TcpClient();
            await client.ConnectAsync(_address.Host, _address.Port, limit.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(request.ToString()), limit.Token);

            var received = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var text = Encoding.UTF8.GetString(received.ToArray());
                if (headersOnly && text.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    break;
                }

                var read = await stream.ReadAsync(buffer, limit.Token);
                if (read == 0)
                {
                    break;
                }

                received.Write(buffer, 0, read);
            }

            var reply = Encoding.UTF8.GetString(received.ToArray());
            var status = int.Parse(reply.Split(' ', 3)[1], CultureInfo.InvariantCulture);
            var split = reply.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return new HttpReply(status, headersOnly ? string.Empty : reply[(split + 4)..]);
        }

        public async ValueTask DisposeAsync()
        {
            // An open event stream does not delay the end.
            using var now = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await _app.StopAsync(now.Token);
            }
            catch (OperationCanceledException)
            {
            }

            await _app.DisposeAsync();
            await Harness.DisposeAsync();
        }
    }
}
