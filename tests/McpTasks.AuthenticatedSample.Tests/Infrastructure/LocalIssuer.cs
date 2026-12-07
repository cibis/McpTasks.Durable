using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>What a token carries; null removes the claim.</summary>
public sealed record TokenSpec
{
    public string? Sub { get; init; } = "user";

    public string? Issuer { get; init; }

    public string? Audience { get; init; }

    public TimeSpan? NotBefore { get; init; } = TimeSpan.FromHours(-1);

    /// <summary>Expiry relative to now; null omits <c>exp</c>.</summary>
    public TimeSpan? Expires { get; init; } = TimeSpan.FromHours(1);

    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>();

    public bool UnknownKey { get; init; }
}

/// <summary>
/// A local OpenID Connect authority in this process: discovery document and JWKS on a loopback
/// port, an RSA key made at start, and a factory of signed tokens.
/// </summary>
public sealed class LocalIssuer : IAsyncDisposable
{
    private const string KeyId = "test-key-1";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RSA _otherRsa = RSA.Create(2048);
    private WebApplication? _app;

    public string Authority { get; private set; } = string.Empty;

    public string Audience { get; } = "mcp-tasks-auth-tests";

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();

        var parameters = _rsa.ExportParameters(false);
        var jwks = new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["kty"] = "RSA",
                ["use"] = "sig",
                ["alg"] = "RS256",
                ["kid"] = KeyId,
                ["n"] = Base64UrlEncoder.Encode(parameters.Modulus),
                ["e"] = Base64UrlEncoder.Encode(parameters.Exponent),
            }),
        }.ToJsonString();

        _app.MapGet("/idp/.well-known/openid-configuration", () => Results.Text(
            new JsonObject
            {
                ["issuer"] = Authority,
                ["jwks_uri"] = Authority + "/jwks",
                ["response_types_supported"] = new JsonArray("code"),
                ["subject_types_supported"] = new JsonArray("public"),
                ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            }.ToJsonString(),
            "application/json"));
        _app.MapGet("/idp/jwks", () => Results.Text(jwks, "application/json"));

        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Authority = address.TrimEnd('/') + "/idp";
    }

    public string Create(TokenSpec spec)
    {
        var now = DateTimeOffset.UtcNow;
        var payload = new JsonObject
        {
            ["iss"] = spec.Issuer ?? Authority,
            ["aud"] = spec.Audience ?? Audience,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N"),
        };
        if (spec.Sub is not null)
        {
            payload["sub"] = spec.Sub;
        }

        if (spec.NotBefore is { } nbf)
        {
            payload["nbf"] = (now + nbf).ToUnixTimeSeconds();
        }

        if (spec.Expires is { } exp)
        {
            payload["exp"] = (now + exp).ToUnixTimeSeconds();
        }

        foreach (var (key, value) in spec.Extra)
        {
            payload[key] = value;
        }

        var key2 = new RsaSecurityKey(spec.UnknownKey ? _otherRsa : _rsa) { KeyId = KeyId };
        return new JsonWebTokenHandler().CreateToken(
            payload.ToJsonString(), new SigningCredentials(key2, SecurityAlgorithms.RsaSha256));
    }

    /// <summary>A valid token of the given subject.</summary>
    public string For(string sub, IReadOnlyDictionary<string, string>? extra = null) =>
        Create(new TokenSpec { Sub = sub, Extra = extra ?? new Dictionary<string, string>() });

    /// <summary>An unsigned token (<c>alg: none</c>) with valid claims.</summary>
    public string AlgNone(string sub)
    {
        var signed = For(sub);
        var payload = signed.Split('.')[1];
        var header = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        return $"{header}.{payload}.";
    }

    /// <summary>A valid token whose payload was replaced (the signature no longer fits).</summary>
    public string Tampered(string sub)
    {
        var parts = For(sub).Split('.');
        var payload = JsonNode.Parse(Base64UrlEncoder.Decode(parts[1]))!.AsObject();
        payload["sub"] = sub + "-other";
        var forged = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        return $"{parts[0]}.{forged}.{parts[2]}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _rsa.Dispose();
        _otherRsa.Dispose();
    }

    /// <summary>The set of named token variants of REF-020 and whether the sample must accept them.</summary>
    public string Variant(string name, string sub) => name switch
    {
        "valid" => For(sub),
        "wrong-audience" => Create(new TokenSpec { Sub = sub, Audience = "someone-else" }),
        "audience-with-suffix" => Create(new TokenSpec { Sub = sub, Audience = Audience + "-x" }),
        "wrong-issuer" => Create(new TokenSpec { Sub = sub, Issuer = "http://127.0.0.1:1/other" }),
        "issuer-trailing-slash" => Create(new TokenSpec { Sub = sub, Issuer = Authority + "/" }),
        "expired-beyond-skew" => Create(new TokenSpec { Sub = sub, Expires = TimeSpan.FromMinutes(-5) }),
        "expired-within-skew" => Create(new TokenSpec { Sub = sub, Expires = TimeSpan.FromSeconds(-20) }),
        "not-yet-valid" => Create(new TokenSpec { Sub = sub, NotBefore = TimeSpan.FromMinutes(10), Expires = TimeSpan.FromHours(1) }),
        "not-yet-valid-within-skew" => Create(new TokenSpec { Sub = sub, NotBefore = TimeSpan.FromSeconds(20) }),
        "no-exp" => Create(new TokenSpec { Sub = sub, Expires = null }),
        "no-sub" => Create(new TokenSpec { Sub = null }),
        "empty-sub" => Create(new TokenSpec { Sub = string.Empty }),
        "unknown-key" => Create(new TokenSpec { Sub = sub, UnknownKey = true }),
        "alg-none" => AlgNone(sub),
        "tampered" => Tampered(sub),
        "malformed" => "this-is-not-a-jwt",
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    internal static JsonDocument ParseJson(string text) => JsonDocument.Parse(text);
}
