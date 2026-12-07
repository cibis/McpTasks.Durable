using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.IdentityModel.JsonWebTokens;

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

[CollectionDefinition(Name)]
public sealed class KeycloakGroup : ICollectionFixture<KeycloakHost>
{
    public const string Name = "Keycloak";
}

/// <summary>
/// Collection fixture of the Realm=Keycloak tests (REF-029 to REF-032): a throwaway Keycloak container
/// (generic Testcontainers container, realm file of deploy/compose/auth mounted), and the authenticated
/// sample as a child process on the fixed port 18200 against it. Started only when a test of the
/// collection runs; the collection runs serially, so the port is never shared. The container is
/// removed at the end (unique name).
/// </summary>
public sealed class KeycloakHost(AuthSampleHost host) : IAsyncLifetime
{
    public const string Image = "quay.io/keycloak/keycloak:26.8.2";
    public const int SamplePort = 18200;
    public const string Audience = "http://127.0.0.1:18200/mcp";
    public const string OtherAudience = "http://127.0.0.1:18299/other";
    public const string Realm = "mcptasks";
    public const string AlicePassword = "Alice-Throwaway-1";
    public const string BobPassword = "Bob-Throwaway-1";
    public const string TestClient = "mcp-test-client";
    public const string OtherClient = "mcp-other-client";

    private const string AdminUser = "kc-admin-throwaway";
    private const string AdminPassword = "Kc-Admin-Throwaway-1";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private IContainer _container = null!;

    public AuthSampleHost Host => host;

    public string ContainerName { get; } = $"mcptasks-keycloak-{Guid.NewGuid():N}";

    /// <summary>http://127.0.0.1:&lt;mapped port&gt;</summary>
    public Uri BaseUrl { get; private set; } = null!;

    /// <summary>The realm issuer as the caller addresses it (this is the <c>iss</c> of every token).</summary>
    public string Issuer { get; private set; } = string.Empty;

    public SampleProcess Sample { get; private set; } = null!;

    public Uri SampleUri { get; } = new($"http://127.0.0.1:{SamplePort}");

    public async ValueTask InitializeAsync()
    {
        EnsurePortFree(SamplePort);

        var realmFile = FindRealmFile();
        _container = new ContainerBuilder(Image)
            .WithName(ContainerName)
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", AdminUser)
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", AdminPassword)
            .WithBindMount(realmFile, "/opt/keycloak/data/import/realm-mcptasks.json", AccessMode.ReadOnly)
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithCommand("start-dev", "--import-realm")
            .Build();
        await _container.StartAsync();

        BaseUrl = new Uri($"http://127.0.0.1:{_container.GetMappedPublicPort(8080)}");
        Issuer = $"{BaseUrl}realms/{Realm}".TrimEnd('/');
        await WaitForDiscoveryAsync();

        Sample = SampleProcess.Start(SampleEnvironment(SamplePort, clockSkewSeconds: null));
        await AuthSampleHost.WaitReadyAsync(Sample, SampleUri);
    }

    public async ValueTask DisposeAsync()
    {
        Sample?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        _http.Dispose();
    }

    /// <summary>The serving environment of the sample against this Keycloak (audience of the realm).</summary>
    public Dictionary<string, string?> SampleEnvironment(int port, int? clockSkewSeconds)
    {
        var env = host.ServingEnvironment(port);
        env["Authentication__Authority"] = Issuer;
        env["Authentication__Audience"] = Audience;
        if (clockSkewSeconds is { } skew)
        {
            env["Authentication__ClockSkewSeconds"] = skew.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return env;
    }

    /// <summary>
    /// A sample process of its own on a free port (own key cache). The audience is still the realm's,
    /// so the tokens of the realm match whatever the port.
    /// </summary>
    public async Task<(SampleProcess Process, Uri BaseUri)> StartOwnSampleAsync(
        int? clockSkewSeconds = null,
        IReadOnlyDictionary<string, string>? extraSettings = null)
    {
        var port = SampleProcess.FreePort();
        var env = SampleEnvironment(port, clockSkewSeconds);
        foreach (var (key, value) in extraSettings ?? new Dictionary<string, string>())
        {
            env[key] = value;
        }

        var process = SampleProcess.Start(env);
        var uri = new Uri($"http://127.0.0.1:{port}");
        try
        {
            await AuthSampleHost.WaitReadyAsync(process, uri);
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return (process, uri);
    }

    /// <summary>An access token by the direct grant (tests only; not the MCP flow).</summary>
    public async Task<string> TokenAsync(string clientId, string user, string password)
    {
        using var response = await _http.PostAsync(
            new Uri($"{Issuer}/protocol/openid-connect/token"),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = clientId,
                ["username"] = user,
                ["password"] = password,
            }));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"direct grant for {user} at {clientId}: {(int)response.StatusCode}");
        return JsonNode.Parse(text)!["access_token"]!.GetValue<string>();
    }

    public Task<string> AliceAsync() => TokenAsync(TestClient, "alice", AlicePassword);

    public Task<string> BobAsync() => TokenAsync(TestClient, "bob", BobPassword);

    public static JsonWebToken Parse(string token) => new(token);

    // ---- admin REST API (realm master, admin-cli) ----

    public async Task<JsonNode?> AdminAsync(HttpMethod method, string path, JsonNode? body = null)
    {
        using var tokenResponse = await _http.PostAsync(
            new Uri(BaseUrl, "/realms/master/protocol/openid-connect/token"),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = AdminUser,
                ["password"] = AdminPassword,
            }));
        Assert.True(tokenResponse.IsSuccessStatusCode, $"admin token: {(int)tokenResponse.StatusCode}");
        var adminToken = JsonNode.Parse(await tokenResponse.Content.ReadAsStringAsync())!["access_token"]!.GetValue<string>();

        using var request = new HttpRequestMessage(method, new Uri(BaseUrl, "/admin/realms/" + Realm + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"admin {method} {path}: {(int)response.StatusCode} {text}");
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    public async Task SetAccessTokenLifespanAsync(int seconds) =>
        await AdminAsync(HttpMethod.Put, string.Empty, new JsonObject { ["accessTokenLifespan"] = seconds });

    /// <summary>Adds an rsa-generated key provider with the given priority; returns its component id.</summary>
    public async Task<string> AddSigningKeyAsync(int priority)
    {
        var realm = await AdminAsync(HttpMethod.Get, string.Empty);
        var realmId = realm!["id"]!.GetValue<string>();
        await AdminAsync(
            HttpMethod.Post,
            "/components",
            new JsonObject
            {
                ["name"] = $"rotated-{priority}",
                ["providerId"] = "rsa-generated",
                ["providerType"] = "org.keycloak.keys.KeyProvider",
                ["parentId"] = realmId,
                ["config"] = new JsonObject
                {
                    ["priority"] = new JsonArray(priority.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                },
            });
        var components = await AdminAsync(HttpMethod.Get, "/components?type=org.keycloak.keys.KeyProvider");
        return components!.AsArray()
            .First(c => c!["name"]!.GetValue<string>() == $"rotated-{priority}")!["id"]!.GetValue<string>();
    }

    /// <summary>The component id of the key provider that publishes the signature key with this <c>kid</c>.</summary>
    public async Task<string> ComponentOfKidAsync(string kid)
    {
        var keys = await AdminAsync(HttpMethod.Get, "/keys");
        return keys!["keys"]!.AsArray()
            .First(k => k!["kid"]!.GetValue<string>() == kid)!["providerId"]!.GetValue<string>();
    }

    public Task RemoveComponentAsync(string componentId) => AdminAsync(HttpMethod.Delete, "/components/" + componentId);

    /// <summary>The <c>kid</c>s the realm's JWKS lists now.</summary>
    public async Task<string[]> JwksKidsAsync()
    {
        var text = await _http.GetStringAsync(new Uri($"{Issuer}/protocol/openid-connect/certs"));
        return JsonNode.Parse(text)!["keys"]!.AsArray().Select(k => k!["kid"]!.GetValue<string>()).ToArray();
    }

    public async Task<JsonNode> DiscoveryAsync() =>
        JsonNode.Parse(await _http.GetStringAsync(new Uri($"{Issuer}/.well-known/openid-configuration")))!;

    private async Task WaitForDiscoveryAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        var last = "no answer";
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var response = await _http.GetAsync(new Uri($"{Issuer}/.well-known/openid-configuration"));
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                last = ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (HttpRequestException ex)
            {
                last = ex.Message;
            }
            catch (TaskCanceledException)
            {
                last = "timeout";
            }

            await Task.Delay(1000);
        }

        var (stdout, stderr) = await _container.GetLogsAsync();
        throw new TimeoutException($"The realm discovery did not answer in 3 minutes ({last}). Log tail:\n{Tail(stdout + stderr)}");
    }

    private static string Tail(string text) => text.Length <= 3000 ? text : text[^3000..];

    private static void EnsurePortFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Port {port} is in use: the Keycloak tests need it for the sample (the audience of the realm names it).", ex);
        }
    }

    private static string FindRealmFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "deploy", "compose", "auth", "realm-mcptasks.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("deploy/compose/auth/realm-mcptasks.json was not found above the test assembly.");
    }
}
