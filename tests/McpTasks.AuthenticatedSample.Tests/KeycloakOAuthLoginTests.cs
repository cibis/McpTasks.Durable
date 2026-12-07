using System.Text.Json;
using McpTasks.AuthenticatedSample.Tests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>
/// The full OAuth login of a real MCP client (the C# SDK, <c>HttpClientTransportOptions.OAuth</c>) against
/// the authenticated sample and Keycloak: 401 with the resource metadata, discovery of the authorization
/// server, authorization code with PKCE through the real login page (headless handler), then MCP calls
/// with the obtained token. The requests the client sends are logged and checked (REF-018, REF-019, REF-020,
/// REF-029 to REF-032, MCP authorization 2026-07-28).
/// </summary>
[Collection(KeycloakGroup.Name)]
[Trait("Category", "AuthSample")]
[Trait("Realm", "Keycloak")]
public sealed class KeycloakOAuthLoginTests(KeycloakHost keycloak)
{
    private static readonly Uri RedirectUri = new("http://127.0.0.1:18201/callback");

    private static void Note(string text)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        TestContext.Current.SendDiagnosticMessage(text);
    }

    private sealed record Session(McpClient Client, RequestLog Log, List<Uri> AuthorizationRequests);

    private static Task<McpClient> ConnectAsync(
        Uri sampleUri,
        RequestLog log,
        List<Uri> authorizationRequests,
        bool dynamicRegistration,
        Func<AuthorizationResult, AuthorizationResult>? tamper = null)
    {
        var oauth = new ClientOAuthOptions
        {
            // The SDK appends offline_access when the authorization server advertises it. These tests omit
            // the scope parameter, so the login does not depend on the realm's optional client scopes.
            ScopeSelector = _ => null,
            RedirectUri = RedirectUri,
            AuthorizationCallbackHandler = async (context, cancellationToken) =>
            {
                authorizationRequests.Add(context.AuthorizationUri);
                Note($"Authorization request scope parameter: '{QueryHelpers.ParseQuery(context.AuthorizationUri.Query).GetValueOrDefault("scope")}'");
                var result = await HeadlessLogin.RunAsync(context, "alice", KeycloakHost.AlicePassword, cancellationToken);
                return tamper is null ? result : tamper(result);
            },
        };
        if (dynamicRegistration)
        {
            oauth.DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "auth-tests-dcr-client" };
        }
        else
        {
            oauth.ClientId = KeycloakHost.TestClient;
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(sampleUri, "/mcp"), OAuth = oauth },
            new HttpClient(new LoggingHandler(log)),
            ownsHttpClient: true);
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }

    private async Task<(RequestLog Log, List<Uri> Authorizations)> RunFlowAsync(bool dynamicRegistration)
    {
        var log = new RequestLog();
        var authorizations = new List<Uri>();
        await using var client = await ConnectAsync(keycloak.SampleUri, log, authorizations, dynamicRegistration);

        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["sleep", "whoami"], tools.Select(t => t.Name).Order().ToArray());

        // whoami as a task through the SDK's tasks extension.
        var whoami = await client.CallToolWithPollingAsync(
            new CallToolRequestParams { Name = "whoami" },
            500,
            TestContext.Current.CancellationToken);
        var text = whoami.Content.OfType<TextContentBlock>().Single().Text;
        using var document = JsonDocument.Parse(text);
        var aliceSubject = KeycloakHost.Parse(await keycloak.AliceAsync()).Subject;
        Assert.Equal(keycloak.Issuer, document.RootElement.GetProperty("iss").GetString());
        Assert.Equal(aliceSubject, document.RootElement.GetProperty("sub").GetString());
        Assert.Equal(
            ["iss", "sub"],
            document.RootElement.GetProperty("claimTypes").EnumerateArray().Select(e => e.GetString()).ToArray());
        return (log, authorizations);
    }

    private static void AssertLoginFlow(RequestLog log, List<Uri> authorizations, bool dynamicRegistration)
    {
        var mcp = log.To("/mcp");
        // 1. Unauthenticated start: 401 with the resource metadata challenge.
        var first = mcp.First();
        Assert.Equal(401, first.Status);
        Assert.StartsWith("Bearer resource_metadata=\"http://127.0.0.1:18200/.well-known/oauth-protected-resource\"", first.WwwAuthenticate);

        // 2. Discovery: protected resource metadata, then the authorization server's metadata.
        Assert.Contains(log.Entries, e => e.Uri.AbsolutePath == "/.well-known/oauth-protected-resource" && e.Status == 200);
        Assert.Contains(log.Entries, e => e.Uri.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal)
            || e.Uri.AbsolutePath.Contains("oauth-authorization-server", StringComparison.Ordinal));

        // 3. Registration.
        var registrations = log.To("clients-registrations");
        if (dynamicRegistration)
        {
            Assert.Contains(registrations, r => r.Method == "POST" && r.Status == 201);
        }
        else
        {
            Assert.Empty(registrations);
        }

        // 4. Authorization request: PKCE S256 and state.
        var authorization = Assert.Single(authorizations);
        var query = QueryHelpers.ParseQuery(authorization.Query);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(query["code_challenge"]));
        Assert.False(string.IsNullOrEmpty(query["state"]));
        Assert.Equal(RedirectUri.ToString(), query["redirect_uri"]);
        if (!dynamicRegistration)
        {
            Assert.Equal(KeycloakHost.TestClient, query["client_id"]);
        }

        // 5. Token request: the code verifier travels with the code.
        var token = Assert.Single(log.To("/protocol/openid-connect/token"), t => t.Form.GetValueOrDefault("grant_type") == "authorization_code");
        Assert.Equal(200, token.Status);
        Assert.True(token.Form.ContainsKey("code_verifier"));
        Assert.True(token.Form.ContainsKey("code"));
        Assert.Equal(RedirectUri.ToString(), token.Form["redirect_uri"]);

        // 6. What the client does with the RFC 8707 resource parameter (recorded; the spec of this repository
        //    does not require the client to send it, and Keycloak ignores it).
        var resourceInAuthorization = query.TryGetValue("resource", out var resourceValue) ? resourceValue.ToString() : null;
        var resourceInToken = token.Form.GetValueOrDefault("resource");
        Note($"RFC 8707 resource parameter: authorization request {(resourceInAuthorization is null ? "NOT sent" : "sent = " + resourceInAuthorization)}; "
            + $"token request {(resourceInToken is null ? "NOT sent" : "sent = " + resourceInToken)}.");
        Note($"client_secret field of the token request: {(token.Form.TryGetValue("client_secret", out var secretField) ? secretField : "absent")}.");
        Note($"Authorization request parameters: [{string.Join(", ", query.Keys.Order())}]; token request fields: [{string.Join(", ", token.Form.Keys.Order())}].");
        Note($"Requests to the authorization server: {string.Join(" | ", log.Entries.Where(e => !e.Uri.AbsolutePath.StartsWith("/mcp", StringComparison.Ordinal)).Select(e => $"{e.Method} {e.Uri.AbsolutePath} {e.Status}"))}");

        // 7. After the login the MCP endpoint was called with success.
        Assert.Contains(mcp, e => e.Status == 200);
    }

    [Fact]
    [Trait("Req", "REF-018")]
    [Trait("Req", "REF-019")]
    [Trait("Req", "REF-020")]
    [Trait("Req", "REF-031")]
    public async Task OAuthLogin_PreRegisteredPublicClient_PkceCodeFlowThenToolCalls()
    {
        var (log, authorizations) = await RunFlowAsync(dynamicRegistration: false);

        AssertLoginFlow(log, authorizations, dynamicRegistration: false);
    }

    [Fact]
    [Trait("Req", "REF-018")]
    [Trait("Req", "REF-019")]
    [Trait("Req", "REF-020")]
    [Trait("Req", "REF-030")]
    [Trait("Req", "REF-031")]
    public async Task OAuthLogin_DynamicClientRegistration_PkceCodeFlowThenToolCalls()
    {
        var (log, authorizations) = await RunFlowAsync(dynamicRegistration: true);

        AssertLoginFlow(log, authorizations, dynamicRegistration: true);
    }

    [Theory]
    [Trait("Req", "REF-030")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OAuthLogin_SdkDefaultScopes_Succeeds(bool dynamicRegistration)
    {
        var scopes = new List<string?>();
        var oauth = new ClientOAuthOptions
        {
            RedirectUri = RedirectUri,
            AuthorizationCallbackHandler = async (context, cancellationToken) =>
            {
                scopes.Add(QueryHelpers.ParseQuery(context.AuthorizationUri.Query).GetValueOrDefault("scope"));
                return await HeadlessLogin.RunAsync(context, "alice", KeycloakHost.AlicePassword, cancellationToken);
            },
        };
        if (dynamicRegistration)
        {
            oauth.DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "auth-tests-dcr-default-scopes" };
        }
        else
        {
            oauth.ClientId = KeycloakHost.TestClient;
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(keycloak.SampleUri, "/mcp"), OAuth = oauth });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEmpty(await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
        Note($"Default scope handling (dynamic registration {dynamicRegistration}): authorization request scope '{string.Join(" | ", scopes)}'.");
    }

    [Fact]
    [Trait("Req", "REF-032")]
    public async Task OAuthLogin_WrongStateReturnedByHandler_ClientFailsBeforeTokenRequest()
    {
        var log = new RequestLog();
        var authorizations = new List<Uri>();
        var loginCompleted = false;

        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var client = await ConnectAsync(
                keycloak.SampleUri, log, authorizations, dynamicRegistration: false,
                tamper: r =>
                {
                    loginCompleted = true;
                    return new AuthorizationResult { Code = r.Code, State = "not-the-state", Iss = r.Iss };
                });
            await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        });

        Note($"Wrong state: {failure?.GetType().Name}: {failure?.Message}");
        Assert.True(loginCompleted, "The login must have succeeded before the state was altered.");
        Assert.NotNull(failure);
        Assert.DoesNotContain(log.Entries, e => e.Form.GetValueOrDefault("grant_type") == "authorization_code");
    }

    [Fact]
    [Trait("Req", "REF-032")]
    public async Task OAuthLogin_WrongIssReturnedByHandler_ClientRefusesBeforeTokenRequest()
    {
        var log = new RequestLog();
        var authorizations = new List<Uri>();
        var loginCompleted = false;

        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var client = await ConnectAsync(
                keycloak.SampleUri, log, authorizations, dynamicRegistration: false,
                tamper: r =>
                {
                    loginCompleted = true;
                    return new AuthorizationResult { Code = r.Code, State = r.State, Iss = "http://127.0.0.1:1/realms/evil" };
                });
            await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        });

        Note($"Wrong iss: {failure?.GetType().Name}: {failure?.Message}");
        Assert.True(loginCompleted, "The login must have succeeded before the iss was altered.");
        Assert.NotNull(failure);
        Assert.DoesNotContain(log.Entries, e => e.Form.GetValueOrDefault("grant_type") == "authorization_code");
    }

    [Fact]
    [Trait("Req", "REF-032")]
    public async Task OAuthLogin_IssParameterOfKeycloak_IsTheRealmIssuer()
    {
        // The iss of the authorization response (RFC 9207) equals the issuer of the discovery document.
        string? seenIss = null;
        var log = new RequestLog();
        await using var client = await ConnectAsync(
            keycloak.SampleUri, log, [], dynamicRegistration: false,
            tamper: r =>
            {
                seenIss = r.Iss;
                return r;
            });
        await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(keycloak.Issuer, seenIss);
    }
}
