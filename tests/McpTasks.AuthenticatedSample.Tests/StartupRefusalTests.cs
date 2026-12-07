using System.Net.Sockets;
using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>Start-up refusals: the real exit code, the key named in the message, no port opened.</summary>
[Trait("Category", "AuthSample")]
public sealed class StartupRefusalTests(AuthSampleHost host)
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(90);

    [Theory]
    [Trait("Req", "REF-016")]
    [InlineData("Authentication__Authority")]
    [InlineData("Authentication__Audience")]
    [InlineData("Authentication__ResourceUrl")]
    public Task Serve_RequiredKeyMissing_RefusesAndNamesKey(string key) =>
        AssertRefusedAsync(env => env.Remove(key), key.Replace("__", ":"));

    [Fact]
    [Trait("Req", "REF-016")]
    public Task Serve_AudienceBlank_RefusesAndNamesKey() =>
        AssertRefusedAsync(env => env["Authentication__Audience"] = "   ", "Authentication:Audience");

    [Theory]
    [Trait("Req", "REF-016")]
    [InlineData("login.example.com/realm")]
    [InlineData("ftp://login.example.com/realm")]
    public Task Serve_AuthorityNotAbsoluteHttpUrl_RefusesAndNamesKey(string authority) =>
        AssertRefusedAsync(env => env["Authentication__Authority"] = authority, "Authentication:Authority");

    [Theory]
    [Trait("Req", "REF-016")]
    [Trait("Req", "REF-017")]
    [InlineData(null)]
    [InlineData("true")]
    public Task Serve_HttpAuthorityWhileHttpsRequired_RefusesAndNamesKey(string? requireHttps) =>
        AssertRefusedAsync(
            env =>
            {
                env["Authentication__Authority"] = "http://127.0.0.1:1/idp";
                env["Authentication__RequireHttpsMetadata"] = requireHttps;
            },
            "Authentication:Authority");

    [Theory]
    [Trait("Req", "REF-016")]
    [InlineData("not a url")]
    [InlineData("/mcp")]
    [InlineData("ftp://mcp.example.com/mcp")]
    [InlineData("https://mcp.example.com/mcp#fragment")]
    public Task Serve_ResourceUrlInvalid_RefusesAndNamesKey(string resourceUrl) =>
        AssertRefusedAsync(env => env["Authentication__ResourceUrl"] = resourceUrl, "Authentication:ResourceUrl");

    [Theory]
    [Trait("Req", "REF-016")]
    [Trait("Req", "REF-017")]
    [InlineData("601")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    public Task Serve_ClockSkewOutOfRange_RefusesAndNamesKey(string value) =>
        AssertRefusedAsync(env => env["Authentication__ClockSkewSeconds"] = value, "Authentication:ClockSkewSeconds");

    [Theory]
    [Trait("Req", "REF-033")]
    [InlineData("4")]
    [InlineData("1441")]
    [InlineData("abc")]
    public Task Serve_KeyRefreshIntervalOutOfRange_RefusesAndNamesKey(string value) =>
        AssertRefusedAsync(env => env["Authentication__KeyRefreshIntervalMinutes"] = value, "Authentication:KeyRefreshIntervalMinutes");

    [Theory]
    [Trait("Req", "REF-033")]
    [InlineData("0")]
    [InlineData("301")]
    [InlineData("abc")]
    public Task Serve_UnknownKeyRefreshOutOfRange_RefusesAndNamesKey(string value) =>
        AssertRefusedAsync(env => env["Authentication__UnknownKeyRefreshSeconds"] = value, "Authentication:UnknownKeyRefreshSeconds");

    [Theory]
    [Trait("Req", "REF-016")]
    [Trait("Req", "REF-017")]
    [InlineData("maybe")]
    [InlineData("1")]
    [InlineData("yes")]
    public Task Serve_RequireHttpsMetadataNotBoolean_RefusesAndNamesKey(string value) =>
        AssertRefusedAsync(env => env["Authentication__RequireHttpsMetadata"] = value, "Authentication:RequireHttpsMetadata");

    [Theory]
    [Trait("Req", "REF-016")]
    [InlineData("https://app.example.com/")]
    [InlineData("*")]
    [InlineData("https://app.example.com/path")]
    public Task Serve_AllowedOriginInvalid_RefusesAndNamesKey(string origin) =>
        AssertRefusedAsync(env => env["Authentication__AllowedOrigins__0"] = origin, "AllowedOrigins");

    [Fact]
    [Trait("Req", "REF-024")]
    public Task Serve_UnknownProvider_Refuses() =>
        AssertRefusedAsync(env => env["Tasks__Provider"] = "oracle", "Provider");

    [Fact]
    [Trait("Req", "REF-024")]
    public Task Serve_SqlServerWithControlConnection_Refuses() =>
        AssertRefusedAsync(
            env =>
            {
                env["Tasks__Provider"] = "sqlserver";
                env["ConnectionStrings__Tasks"] = "Server=127.0.0.1,1;Database=x;User Id=u;Password=p;TrustServerCertificate=True";
                env["ConnectionStrings__TasksControl"] = host.AppConnection;
            },
            "TasksControl");

    [Theory]
    [Trait("Req", "REF-026")]
    [Trait("Req", "REF-027")]
    [InlineData("not a uri")]
    [InlineData("http://vault.vault.azure.net/keys/k")]
    [InlineData("https://vault.vault.azure.net/secrets/k")]
    [InlineData("https://vault.vault.azure.net/keys/")]
    [InlineData("https://vault.vault.azure.net/keys/k/v/extra")]
    [InlineData("/keys/k")]
    public Task Serve_KeyVaultKeyIdMalformed_RefusesAndNamesSetting(string keyId) =>
        AssertRefusedAsync(
            env =>
            {
                env["Sample__DataProtection__KeyVaultKeyId"] = keyId;
                env["ConnectionStrings__Tasks"] = "Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p;Timeout=3";
            },
            "Sample:DataProtection:KeyVaultKeyId");

    [Theory]
    [Trait("Req", "REF-026")]
    [Trait("Req", "REF-027")]
    [InlineData("not a uri")]
    [InlineData("http://vault.vault.azure.net/keys/k")]
    [InlineData("https://vault.vault.azure.net/secrets/k")]
    public async Task Migrate_KeyVaultKeyIdMalformed_RefusesAndNamesSetting(string keyId)
    {
        var env = AuthSampleHost.Environment("Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p;Timeout=3");
        env["Sample__DataProtection__KeyVaultKeyId"] = keyId;
        using var process = SampleProcess.Start(env, "migrate");

        var code = await process.WaitForExitCodeAsync(ExitTimeout);

        Assert.NotEqual(0, code);
        AssertNamesKey(process.Output, "Sample:DataProtection:KeyVaultKeyId");
    }

    [Fact]
    [Trait("Req", "REF-016")]
    [Trait("Req", "REF-024")]
    public async Task Migrate_NoAuthenticationKeys_ExitsZero()
    {
        var env = AuthSampleHost.Environment(host.AppConnection.Replace("Username=mcptasks_app;Password=app-password", "Username=postgres;Password=postgres"));
        using var process = SampleProcess.Start(env, "migrate");

        var code = await process.WaitForExitCodeAsync(ExitTimeout);

        Assert.True(code == 0, process.Output);
    }

    private static void AssertNamesKey(string output, string key)
    {
        var alternative = key.Replace(':', '_').Replace("__", "_");
        Assert.True(
            output.Contains(key, StringComparison.OrdinalIgnoreCase)
            || output.Contains(key.Replace(":", "__"), StringComparison.OrdinalIgnoreCase)
            || output.Contains(alternative, StringComparison.OrdinalIgnoreCase),
            $"The message does not name '{key}'. Output:\n{output}");
    }

    private async Task AssertRefusedAsync(Action<Dictionary<string, string?>> change, string key)
    {
        var port = SampleProcess.FreePort();
        var env = host.ServingEnvironment(port);
        change(env);
        using var process = SampleProcess.Start(env);
        var code = await process.WaitForExitCodeAsync(ExitTimeout);

        Assert.NotEqual(0, code);
        AssertNamesKey(process.Output, key);
        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync("127.0.0.1", port));
    }
}
