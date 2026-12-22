using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>PRO-082: the body the library buffers is at most max(MaxArgumentsBytes, MaxAnswerBytes) + 64 KiB.</summary>
public sealed class BufferedBodyLimitTests
{
    private const int Extra = 64 * 1024;
    private const string Marker = "body-marker-5521";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static byte[] Body(int targetBytes)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = ProtocolHarness.ToolName,
                ["arguments"] = new JsonObject { ["text"] = Marker },
                ["_meta"] = McpTestConnection.Meta(),
            },
        };
        var baseSize = Encoding.UTF8.GetByteCount(message.ToJsonString());
        message["params"]!["arguments"]!["text"] = Marker + new string('a', targetBytes - baseSize);
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        Assert.Equal(targetBytes, bytes.Length);
        return bytes;
    }

    [Theory]
    [Trait("Req", "PRO-082")]
    [InlineData(1024, 1024, null, true)]
    [InlineData(1024, 1024, "2025-11-25", true)]
    [InlineData(1024, 1024, null, false)]
    [InlineData(1024, 4096, null, true)]
    [InlineData(4096, 1024, null, true)]
    [InlineData(1024, 4096, "2025-11-25", false)]
    public async Task Body_OverTheLimit_Gets413AndRunsNothing(int arguments, int answers, string? header, bool length)
    {
        await using var server = await BodyServer.StartAsync(arguments, answers);
        var limit = Math.Max(arguments, answers) + Extra;

        var response = await server.PostAsync(Body(limit + 1), header, length);

        Assert.True(response.Status == HttpStatusCode.RequestEntityTooLarge, response.Status.ToString());
        Assert.DoesNotContain("jsonrpc", response.Body, StringComparison.Ordinal);
        Assert.Empty(server.Harness.Enqueued);
        Assert.Empty(server.Harness.DatabaseCalls);
        Assert.Empty(server.Harness.Log.Of(Calls.ResolveOwner));
        Assert.Equal(0, server.Harness.ToolRuns);
        var warning = Assert.Single(server.Harness.Logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(
            server.Harness.Logs.Entries, e => e.Message.Contains(Marker, StringComparison.Ordinal));
        Assert.NotNull(warning);
    }

    [Theory]
    [Trait("Req", "PRO-082")]
    [InlineData(null, true)]
    [InlineData("2026-07-28", true)]
    [InlineData(null, false)]
    [InlineData("2026-07-28", false)]
    public async Task Body_AtTheLimit_IsNotRefusedForItsSize(string? header, bool length)
    {
        await using var server = await BodyServer.StartAsync(1024, 1024);

        var response = await server.PostAsync(Body(1024 + Extra), header, length);

        Assert.True(response.Status != HttpStatusCode.RequestEntityTooLarge, response.Status.ToString());
    }

    /// <summary>A stateless web host with Protocol over the harness's fakes and small size options.</summary>
    private sealed class BodyServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _address;
        private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(20) };

        private BodyServer(ProtocolHarness harness, WebApplication app, string address)
        {
            Harness = harness;
            _app = app;
            _address = address;
        }

        public ProtocolHarness Harness { get; }

        public static async Task<BodyServer> StartAsync(int arguments, int answers)
        {
            var harness = new ProtocolHarness(o =>
            {
                o.MaxArgumentsBytes = arguments;
                o.MaxAnswerBytes = answers;
            });
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            foreach (var descriptor in harness.Descriptors)
            {
                ((ICollection<ServiceDescriptor>)builder.Services).Add(descriptor);
            }

            builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true);
            var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            app.MapMcp();
            await app.StartAsync(Token);
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.First();
            return new BodyServer(harness, app, address);
        }

        /// <summary>Posts a body, with a <c>Content-Length</c> or chunked (length found while reading).</summary>
        public async Task<(HttpStatusCode Status, string Body)> PostAsync(byte[] body, string? header, bool withLength)
        {
            HttpContent content = withLength
                ? new ByteArrayContent(body)
                : new StreamContent(new MemoryStream(body));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            using var request = new HttpRequestMessage(HttpMethod.Post, _address) { Content = content };
            if (!withLength)
            {
                request.Headers.TransferEncodingChunked = true;
                content.Headers.ContentLength = null;
            }

            request.Headers.Add("Accept", "application/json, text/event-stream");
            if (header is not null)
            {
                request.Headers.Add("MCP-Protocol-Version", header);
            }

            request.Headers.Add("Mcp-Method", "tools/call");
            request.Headers.Add("Mcp-Name", ProtocolHarness.ToolName);

            using var response = await _client.SendAsync(request, Token);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Token));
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
