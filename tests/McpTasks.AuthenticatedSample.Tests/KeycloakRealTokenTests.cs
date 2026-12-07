using System.Text.Json;
using System.Text.Json.Nodes;
using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>
/// The authenticated sample against a real OpenID Connect provider (Keycloak, realm mcptasks) and real
/// tokens from it (REF-029 to REF-032 and the token rules REF-018 to REF-023). Direct-grant tokens are a
/// test shortcut; the full login is in <see cref="KeycloakOAuthLoginTests"/>.
/// </summary>
[Collection(KeycloakGroup.Name)]
[Trait("Category", "AuthSample")]
[Trait("Realm", "Keycloak")]
public sealed class KeycloakRealTokenTests(KeycloakHost keycloak) : IDisposable
{
    private static readonly string[] ActiveStatuses = ["queued", "working"];

    private readonly McpHttp _client = new(keycloak.SampleUri);

    public void Dispose() => _client.Dispose();

    [Fact]
    [Trait("Req", "REF-020")]
    [Trait("Req", "REF-031")]
    public async Task AliceToken_FromKeycloak_IsAcceptedAndCreatesTask()
    {
        var token = await keycloak.AliceAsync();

        var created = await _client.SleepAsync(60, token);
        try
        {
            Assert.Equal(200, created.Status);
            Assert.NotNull(created.TaskId);
        }
        finally
        {
            if (created.TaskId is { } id)
            {
                await _client.CancelAsync(id, token);
            }
        }
    }

    [Fact]
    [Trait("Req", "REF-031")]
    [Trait("Req", "REF-030")]
    public async Task AliceToken_Claims_AreIssuerSubjectExpiryAudienceUsernameEmail()
    {
        var jwt = KeycloakHost.Parse(await keycloak.AliceAsync());

        Assert.Equal(keycloak.Issuer, jwt.Issuer);
        Assert.False(string.IsNullOrEmpty(jwt.Subject));
        Assert.Contains(KeycloakHost.Audience, jwt.Audiences);
        Assert.Equal(300, (jwt.ValidTo - jwt.IssuedAt).TotalSeconds);
        Assert.Equal("alice", jwt.GetPayloadValue<string>("preferred_username"));
        Assert.Equal("alice@example.test", jwt.GetPayloadValue<string>("email"));
    }

    [Fact]
    [Trait("Req", "REF-031")]
    public async Task OtherClientToken_Claims_CarryOnlyTheOtherAudience()
    {
        var jwt = KeycloakHost.Parse(await keycloak.TokenAsync(KeycloakHost.OtherClient, "alice", KeycloakHost.AlicePassword));

        Assert.Contains(KeycloakHost.OtherAudience, jwt.Audiences);
        Assert.DoesNotContain(KeycloakHost.Audience, jwt.Audiences);
    }

    [Fact]
    [Trait("Req", "REF-023")]
    [Trait("Req", "REF-021")]
    public async Task Whoami_AsTask_ReportsRealmIssuerAndAliceSubjectOnly()
    {
        var token = await keycloak.AliceAsync();
        var jwt = KeycloakHost.Parse(token);

        var created = await _client.CallToolAsync("whoami", new JsonObject(), token);
        var done = await _client.WaitForStatusAsync(created.TaskId!, token, "completed", "failed");

        Assert.Equal("completed", done.TaskStatus);
        using var document = JsonDocument.Parse(done.ResultText!);
        var root = document.RootElement;
        Assert.Equal(["claimTypes", "iss", "sub"], root.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(keycloak.Issuer, root.GetProperty("iss").GetString());
        Assert.Equal(jwt.Subject, root.GetProperty("sub").GetString());
        Assert.Equal(["iss", "sub"], root.GetProperty("claimTypes").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    [Trait("Req", "REF-022")]
    public async Task AliceAndBob_RealTokens_SeeOnlyTheirOwnTasks()
    {
        var alice = await keycloak.AliceAsync();
        var bob = await keycloak.BobAsync();
        var id = (await _client.SleepAsync(60, alice)).TaskId!;

        try
        {
            var unknownId = Guid.NewGuid().ToString("N");
            var other = await _client.GetAsync(id, bob);
            var unknown = await _client.GetAsync(unknownId, bob);

            Assert.Equal(-32602, unknown.ErrorCode);
            Assert.Equal(unknown.ErrorCode, other.ErrorCode);
            Assert.Equal(unknown.ErrorMessage!.Replace(unknownId, "<id>"), other.ErrorMessage!.Replace(id, "<id>"));

            var cancelByBob = await _client.CancelAsync(id, bob);
            Assert.Equal(-32602, cancelByBob.ErrorCode);
            Assert.Contains((await _client.GetAsync(id, alice)).TaskStatus, ActiveStatuses);
        }
        finally
        {
            await _client.CancelAsync(id, alice);
        }
    }

    [Fact]
    [Trait("Req", "REF-020")]
    [Trait("Req", "REF-018")]
    [Trait("Req", "REF-031")]
    public async Task OtherClientToken_WrongAudience_Is401InvalidToken()
    {
        var token = await keycloak.TokenAsync(KeycloakHost.OtherClient, "alice", KeycloakHost.AlicePassword);

        var reply = await _client.SleepAsync(1, token);

        Assert.Equal(401, reply.Status);
        Assert.StartsWith("Bearer error=\"invalid_token\"", reply.Challenge);
        Assert.Contains("resource_metadata=\"http://127.0.0.1:18200/.well-known/oauth-protected-resource\"", reply.Challenge);
        Assert.Null(reply.TaskId);
    }

    [Fact]
    [Trait("Req", "REF-018")]
    public async Task NoToken_Is401WithResourceMetadataChallenge()
    {
        var reply = await _client.SleepAsync(1, token: null);

        Assert.Equal(401, reply.Status);
        Assert.Equal(
            "Bearer resource_metadata=\"http://127.0.0.1:18200/.well-known/oauth-protected-resource\"",
            reply.Challenge);
    }

    [Fact]
    [Trait("Req", "REF-019")]
    public async Task Metadata_ListsKeycloakIssuerAsAuthorizationServer()
    {
        var reply = await _client.GetPathAsync("/.well-known/oauth-protected-resource");

        Assert.Equal(200, reply.Status);
        Assert.Equal("application/json", reply.ContentType);
        var root = JsonNode.Parse(reply.Body)!.AsObject();
        Assert.Equal(["authorization_servers", "bearer_methods_supported", "resource"], root.Select(p => p.Key).Order().ToArray());
        Assert.Equal([keycloak.Issuer], root["authorization_servers"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(KeycloakHost.Audience, root["resource"]!.GetValue<string>());
    }

    [Fact]
    [Trait("Req", "REF-032")]
    public async Task Discovery_PublishesPkceRegistrationAndIssParameter_NoClientIdMetadataDocuments()
    {
        var discovery = await keycloak.DiscoveryAsync();
        var scopes = await keycloak.AdminAsync(HttpMethod.Get, "/client-scopes");
        TestContext.Current.TestOutputHelper?.WriteLine(
            "scopes_supported: " + discovery["scopes_supported"]?.ToJsonString()
            + "; realm client scopes: " + string.Join(",", scopes!.AsArray().Select(s => s!["name"]!.GetValue<string>())));

        Assert.Equal(keycloak.Issuer, discovery["issuer"]!.GetValue<string>());
        Assert.Contains("S256", discovery["code_challenge_methods_supported"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(discovery["registration_endpoint"]?.GetValue<string>()));
        Assert.True(discovery["authorization_response_iss_parameter_supported"]!.GetValue<bool>());
        Assert.Null(discovery["client_id_metadata_document_supported"]);
    }

    [Fact]
    [Trait("Req", "REF-020")]
    public async Task ExpiredKeycloakToken_IsRefused401()
    {
        var (process, uri) = await keycloak.StartOwnSampleAsync(clockSkewSeconds: 0);
        using (process)
        using (var client = new McpHttp(uri))
        {
            await keycloak.SetAccessTokenLifespanAsync(5);
            try
            {
                var token = await keycloak.AliceAsync();
                var jwt = KeycloakHost.Parse(token);
                Assert.Equal(5, (jwt.ValidTo - jwt.IssuedAt).TotalSeconds);

                // Before expiry the token is accepted (the first request also loads the keys).
                var first = await client.SleepAsync(1, token);
                Assert.Equal(200, first.Status);

                // Wait for the token's own expiry, then poll (the container clock may differ a little).
                var deadline = jwt.ValidTo.AddSeconds(30);
                Reply last;
                do
                {
                    var remaining = jwt.ValidTo.AddSeconds(1) - DateTime.UtcNow;
                    await Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                    last = await client.SleepAsync(1, token);
                }
                while (last.Status == 200 && DateTime.UtcNow < deadline);

                Assert.Equal(401, last.Status);
                Assert.StartsWith("Bearer error=\"invalid_token\"", last.Challenge);
            }
            finally
            {
                await keycloak.SetAccessTokenLifespanAsync(300);
            }
        }
    }
}
