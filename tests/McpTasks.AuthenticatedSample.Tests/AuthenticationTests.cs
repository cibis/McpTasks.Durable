using System.Text.Json;
using System.Text.Json.Nodes;
using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>The 401 challenge, token validation, the Origin rule, anonymous paths (REF-017 to REF-020, REF-025).</summary>
public abstract class AuthenticationTestsBase(SampleTarget target) : IDisposable
{
    private readonly McpHttp _client = new(target.BaseUri);

    private string MetadataUrl => $"{target.BaseUri.GetLeftPart(UriPartial.Authority)}/.well-known/oauth-protected-resource";

    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    [Trait("Req", "REF-018")]
    public async Task Mcp_NoAuthorization_Is401WithResourceMetadataChallenge()
    {
        var reply = await _client.SleepAsync(1, token: null);

        Assert.Equal(401, reply.Status);
        Assert.Equal($"Bearer resource_metadata=\"{MetadataUrl}\"", reply.Challenge);
        Assert.Null(reply.TaskId);
    }

    [Fact]
    [Trait("Req", "REF-018")]
    public async Task Mcp_NonBearerScheme_Is401WithFirstForm()
    {
        var reply = await _client.CallToolAsync("whoami", new JsonObject(), token: null, authorization: "Basic dXNlcjpwYXNz");

        Assert.Equal(401, reply.Status);
        Assert.Equal($"Bearer resource_metadata=\"{MetadataUrl}\"", reply.Challenge);
    }

    [Fact]
    [Trait("Req", "REF-018")]
    public async Task Mcp_ValidTokenInQueryString_Is401WithFirstForm()
    {
        var token = target.Issuer.For("query-user");

        var reply = await _client.CallToolAsync(
            "sleep", new JsonObject { ["seconds"] = 1 }, token: null, query: $"?access_token={token}");

        Assert.Equal(401, reply.Status);
        Assert.Equal($"Bearer resource_metadata=\"{MetadataUrl}\"", reply.Challenge);
    }

    [Theory]
    [Trait("Req", "REF-018")]
    [Trait("Req", "REF-020")]
    [InlineData("wrong-audience")]
    [InlineData("audience-with-suffix")]
    [InlineData("wrong-issuer")]
    [InlineData("issuer-trailing-slash")]
    [InlineData("expired-beyond-skew")]
    [InlineData("not-yet-valid")]
    [InlineData("no-exp")]
    [InlineData("no-sub")]
    [InlineData("empty-sub")]
    [InlineData("unknown-key")]
    [InlineData("alg-none")]
    [InlineData("tampered")]
    [InlineData("malformed")]
    public async Task Mcp_InvalidToken_Is401InvalidTokenWithEmptyBody(string variant)
    {
        var token = target.Issuer.Variant(variant, "invalid-" + variant);

        var reply = await _client.SleepAsync(1, token);

        Assert.Equal(401, reply.Status);
        Assert.Equal($"Bearer error=\"invalid_token\", resource_metadata=\"{MetadataUrl}\"", reply.Challenge);
        Assert.Equal(string.Empty, reply.Body);
        Assert.Null(reply.TaskId);
    }

    [Theory]
    [Trait("Req", "REF-020")]
    [InlineData("valid")]
    [InlineData("expired-within-skew")]
    [InlineData("not-yet-valid-within-skew")]
    public async Task Mcp_AcceptableToken_CreatesTask(string variant)
    {
        var token = target.Issuer.Variant(variant, "accepted-" + variant);

        var reply = await _client.SleepAsync(1, token);

        Assert.Equal(200, reply.Status);
        Assert.NotNull(reply.TaskId);
    }

    [Fact]
    [Trait("Req", "REF-020")]
    public async Task Mcp_ValidToken_RunsToolToCompletion()
    {
        var token = target.Issuer.For("sleeper-" + Guid.NewGuid().ToString("N"));
        const int toolSeconds = 1;
        var created = await _client.SleepAsync(toolSeconds, token);
        Assert.NotNull(created.TaskId);

        // Tool duration plus a generous margin for claim latency and first-request warm-up on a loaded 2-core runner.
        var done = await _client.WaitForStatusAsync(
            created.TaskId!, token, TimeSpan.FromSeconds(toolSeconds + 120), "completed", "failed", "cancelled");

        Assert.True(
            done.TaskStatus == "completed",
            $"Expected status 'completed' but got '{done.TaskStatus}'. Full tasks/get body (statusMessage, error, reason):\n{done.Body}\n"
            + $"Last 40 lines of the sample's output:\n{target.Tail()}");
        Assert.Equal("slept 1 s", done.ResultText);
    }

    [Fact]
    [Trait("Req", "REF-023")]
    public async Task Sleep_SecondsOutOfRange_IsErrorResult()
    {
        var token = target.Issuer.For("range-" + Guid.NewGuid().ToString("N"));
        var created = await _client.SleepAsync(0, token);

        var done = await _client.WaitForStatusAsync(created.TaskId!, token, "completed", "failed");

        Assert.True(done.ToolIsError, done.Body);
    }

    [Fact]
    [Trait("Req", "REF-023")]
    public async Task ToolsList_Offers_ExactlySleepAndWhoami()
    {
        var token = target.Issuer.For("lister");

        var reply = await _client.SendAsync("tools/list", "tools/list", new JsonObject(), token);

        Assert.Equal(200, reply.Status);
        var names = reply.Result!.Value.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).Order().ToArray();
        Assert.Equal(["sleep", "whoami"], names);
    }

    [Fact]
    [Trait("Req", "REF-017")]
    public async Task Mcp_UnlistedOriginWithValidToken_Is403()
    {
        var reply = await _client.SleepAsync(
            1, target.Issuer.For("origin-user"), new Dictionary<string, string> { ["Origin"] = "https://evil.example.com" });

        Assert.Equal(403, reply.Status);
    }

    [Fact]
    [Trait("Req", "REF-017")]
    public async Task Mcp_UnlistedOriginWithoutToken_Is403NotChallenge()
    {
        var reply = await _client.SleepAsync(
            1, token: null, new Dictionary<string, string> { ["Origin"] = "https://evil.example.com" });

        Assert.Equal(403, reply.Status);
        Assert.Null(reply.Challenge);
    }

    [Fact]
    [Trait("Req", "REF-017")]
    public async Task Mcp_UnlistedOriginWithInvalidToken_Is403()
    {
        var reply = await _client.SleepAsync(
            1, target.Issuer.Variant("wrong-audience", "x"), new Dictionary<string, string> { ["Origin"] = "https://evil.example.com" });

        Assert.Equal(403, reply.Status);
    }

    [Fact]
    [Trait("Req", "REF-017")]
    public async Task Mcp_ListedOriginWithValidToken_CreatesTask()
    {
        var reply = await _client.SleepAsync(
            1, target.Issuer.For("origin-ok"), new Dictionary<string, string> { ["Origin"] = AuthSampleHost.AllowedOrigin });

        Assert.Equal(200, reply.Status);
        Assert.NotNull(reply.TaskId);
    }

    [Fact]
    [Trait("Req", "REF-017")]
    public async Task Mcp_ListedOriginWithoutToken_Is401()
    {
        var reply = await _client.SleepAsync(
            1, token: null, new Dictionary<string, string> { ["Origin"] = AuthSampleHost.AllowedOrigin });

        Assert.Equal(401, reply.Status);
    }

    [Fact]
    [Trait("Req", "REF-017")]
    public async Task Health_WithUnlistedOrigin_IsNotAffected()
    {
        var reply = await _client.GetPathAsync("/health/live", new Dictionary<string, string> { ["Origin"] = "https://evil.example.com" });

        Assert.Equal(200, reply.Status);
    }

    [Theory]
    [Trait("Req", "REF-025")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/health/startup")]
    public async Task Health_WithoutToken_Is200(string path)
    {
        var reply = await _client.GetPathAsync(path);

        Assert.Equal(200, reply.Status);
    }

    [Fact]
    [Trait("Req", "REF-025")]
    public async Task Mcp_GetWithoutToken_Is401()
    {
        var reply = await _client.GetPathAsync("/mcp");

        Assert.Equal(401, reply.Status);
    }

    [Fact]
    [Trait("Req", "REF-019")]
    public async Task Metadata_WithoutToken_HasExactlyTheDocumentedMembers()
    {
        var reply = await _client.GetPathAsync("/.well-known/oauth-protected-resource");

        Assert.Equal(200, reply.Status);
        Assert.Equal("application/json", reply.ContentType);
        using var document = JsonDocument.Parse(reply.Body);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(
            ["authorization_servers", "bearer_methods_supported", "resource"],
            root.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(AuthSampleHost.ResourceUrl(target.BaseUri.Port), root.GetProperty("resource").GetString());
        Assert.Equal([target.Issuer.Authority], root.GetProperty("authorization_servers").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(["header"], root.GetProperty("bearer_methods_supported").EnumerateArray().Select(e => e.GetString()).ToArray());
    }
}

/// <summary>The checks above against the child process of polling mode, with the process-output checks (REF-028).</summary>
[Trait("Category", "AuthSample")]
public sealed class AuthenticationTests(AuthSampleHost host) : AuthenticationTestsBase(host.Target)
{
    [Fact]
    [Trait("Req", "REF-028")]
    public void Serve_ProductionWithoutKeyVault_LogsOneUnprotectedKeyRingWarning()
    {
        var output = host.Server.Output;

        Assert.True(CountWarnings(output) == 1, output);
    }

    [Fact]
    [Trait("Req", "REF-028")]
    [Trait("Req", "REF-038")]
    [Trait("Req", "HST-043")]
    public void Serve_UsesDataProtection_LogsNoLibraryUnencryptedRequestsWarning()
    {
        var output = host.Server.Output;

        // The library warning (HST-043) names DD-12 and UseDataProtection; the sample uses UseDataProtection(), so it must not appear.
        Assert.DoesNotContain("DD-12", output, StringComparison.OrdinalIgnoreCase);
    }

    internal static int CountWarnings(string output) =>
        System.Text.RegularExpressions.Regex.Count(output, @"\swarn:[^\n]*not protected at rest", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
