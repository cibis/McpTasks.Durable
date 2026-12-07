using System.Text.Json;
using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>A sample server with Authentication:Scopes set (spaces and commas, a blank entry, a duplicate).</summary>
public sealed class ScopedServerFixture(AuthSampleHost host) : IAsyncLifetime
{
    private SampleProcess? _process;

    public Uri BaseUri { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var (process, uri) = await host.StartServingAsync(
            env => env["Authentication__Scopes"] = "api://x/a,  api://x/b api://x/c ,, api://x/a");
        _process = process;
        BaseUri = uri;
    }

    public ValueTask DisposeAsync()
    {
        _process?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Publishing the configured scopes (REF-039).</summary>
[Trait("Category", "AuthSample")]
public sealed class PublishedScopesTests(AuthSampleHost host, ScopedServerFixture scoped) : IClassFixture<ScopedServerFixture>, IDisposable
{
    private const string Scope = "scope=\"api://x/a api://x/b api://x/c\"";

    private readonly McpHttp _scopedClient = new(scoped.BaseUri);
    private readonly McpHttp _plainClient = new(host.BaseUri);

    private string ScopedMetadataUrl => $"{scoped.BaseUri.GetLeftPart(UriPartial.Authority)}/.well-known/oauth-protected-resource";

    public void Dispose()
    {
        _scopedClient.Dispose();
        _plainClient.Dispose();
    }

    [Fact]
    [Trait("Req", "REF-039")]
    public async Task Metadata_ScopesConfigured_ListsThemOnceInConfiguredOrder()
    {
        var reply = await _scopedClient.GetPathAsync("/.well-known/oauth-protected-resource");

        Assert.Equal(200, reply.Status);
        using var document = JsonDocument.Parse(reply.Body);
        var root = document.RootElement;
        Assert.Equal(
            ["api://x/a", "api://x/b", "api://x/c"],
            root.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(
            ["authorization_servers", "bearer_methods_supported", "resource", "scopes_supported"],
            root.EnumerateObject().Select(p => p.Name).Order().ToArray());
    }

    [Fact]
    [Trait("Req", "REF-039")]
    public async Task Mcp_ScopesConfiguredNoToken_ChallengeCarriesScopeAfterResourceMetadata()
    {
        var reply = await _scopedClient.SleepAsync(1, token: null);

        Assert.Equal(401, reply.Status);
        Assert.Equal($"Bearer resource_metadata=\"{ScopedMetadataUrl}\", {Scope}", reply.Challenge);
    }

    [Fact]
    [Trait("Req", "REF-039")]
    public async Task Mcp_ScopesConfiguredInvalidToken_ChallengeCarriesScopeAfterResourceMetadata()
    {
        var reply = await _scopedClient.SleepAsync(1, host.Issuer.Variant("wrong-audience", "scoped-invalid"));

        Assert.Equal(401, reply.Status);
        Assert.Equal(
            $"Bearer error=\"invalid_token\", resource_metadata=\"{ScopedMetadataUrl}\", {Scope}", reply.Challenge);
    }

    [Fact]
    [Trait("Req", "REF-039")]
    [Trait("Req", "REF-020")]
    public async Task Mcp_ScopesConfiguredTokenWithoutScopeClaim_IsStillAccepted()
    {
        // The setting only publishes; token acceptance does not look at scopes.
        var reply = await _scopedClient.SleepAsync(1, host.Issuer.For("scoped-valid"));

        Assert.Equal(200, reply.Status);
        Assert.NotNull(reply.TaskId);
    }

    [Fact]
    [Trait("Req", "REF-039")]
    public async Task ScopesUnset_MetadataAndChallengesHaveNoScopeParts()
    {
        var metadata = await _plainClient.GetPathAsync("/.well-known/oauth-protected-resource");
        using var document = JsonDocument.Parse(metadata.Body);
        Assert.False(document.RootElement.TryGetProperty("scopes_supported", out _));

        var none = await _plainClient.SleepAsync(1, token: null);
        Assert.DoesNotContain("scope=", none.Challenge);
        var invalid = await _plainClient.SleepAsync(1, host.Issuer.Variant("tampered", "plain-invalid"));
        Assert.DoesNotContain("scope=", invalid.Challenge);
    }

    [Theory]
    [Trait("Req", "REF-039")]
    [InlineData("")]
    [InlineData(" , ,  ")]
    public async Task ScopesBlank_BehavesAsUnset(string value)
    {
        var (process, uri) = await host.StartServingAsync(env => env["Authentication__Scopes"] = value);
        using (process)
        using (var client = new McpHttp(uri))
        {
            var metadata = await client.GetPathAsync("/.well-known/oauth-protected-resource");
            using var document = JsonDocument.Parse(metadata.Body);
            Assert.False(document.RootElement.TryGetProperty("scopes_supported", out _));

            var reply = await client.SleepAsync(1, token: null);
            Assert.Equal(
                $"Bearer resource_metadata=\"{uri.GetLeftPart(UriPartial.Authority)}/.well-known/oauth-protected-resource\"",
                reply.Challenge);
        }
    }
}
