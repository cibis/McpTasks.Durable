using System.Globalization;

namespace McpTasks.Sample.Authenticated;

/// <summary>
/// The <c>Authentication:</c> configuration, read and checked in one place. Nothing has a default
/// for the three required keys: a server that cannot verify tokens does not start (fail closed).
/// </summary>
/// <remarks>REF-016, REF-017, REF-033</remarks>
internal sealed record AuthenticationSettings(
    string Authority,
    string Audience,
    string ResourceUrl,
    bool RequireHttpsMetadata,
    int ClockSkewSeconds,
    int KeyRefreshIntervalMinutes,
    int UnknownKeyRefreshSeconds,
    IReadOnlyList<string> Scopes)
{
    private const int MaxClockSkewSeconds = 600;
    private const int MinKeyRefreshIntervalMinutes = 5; // the identity library refuses less
    private const int MaxKeyRefreshIntervalMinutes = 1440;
    private const int MaxUnknownKeyRefreshSeconds = 300;

    /// <summary>The URL of the protected resource metadata, named in every 401 challenge.</summary>
    public string MetadataUrl
    {
        get
        {
            var resource = new Uri(ResourceUrl);
            return resource.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-protected-resource";
        }
    }

    /// <summary>Reads the section; throws <see cref="InvalidOperationException"/> naming the key at fault.</summary>
    public static AuthenticationSettings Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("Authentication");

        var requireHttps = true;
        if (section["RequireHttpsMetadata"] is { Length: > 0 } flag)
        {
            requireHttps = bool.TryParse(flag, out var parsed)
                ? parsed
                : throw Invalid("Authentication:RequireHttpsMetadata", "must be true or false");
        }

        var skew = 60;
        if (section["ClockSkewSeconds"] is { Length: > 0 } skewText)
        {
            skew = int.TryParse(skewText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                && seconds <= MaxClockSkewSeconds
                ? seconds
                : throw Invalid("Authentication:ClockSkewSeconds", "must be a whole number from 0 to 600");
        }

        var keyRefresh = ReadInt(section, "KeyRefreshIntervalMinutes", 15, MinKeyRefreshIntervalMinutes, MaxKeyRefreshIntervalMinutes);
        var unknownKeyRefresh = ReadInt(section, "UnknownKeyRefreshSeconds", 30, 1, MaxUnknownKeyRefreshSeconds);

        var authority = Required(section, "Authority");
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var authorityUri)
            || !(authorityUri.Scheme == Uri.UriSchemeHttps || (authorityUri.Scheme == Uri.UriSchemeHttp && !requireHttps)))
        {
            throw Invalid(
                "Authentication:Authority",
                "must be an absolute https URL (http only with Authentication:RequireHttpsMetadata=false)");
        }

        var audience = Required(section, "Audience");

        var resource = Required(section, "ResourceUrl");
        if (!Uri.TryCreate(resource, UriKind.Absolute, out var resourceUri)
            || (resourceUri.Scheme != Uri.UriSchemeHttps && resourceUri.Scheme != Uri.UriSchemeHttp)
            || resource.Contains('#', StringComparison.Ordinal))
        {
            throw Invalid("Authentication:ResourceUrl", "must be an absolute http or https URL without a fragment");
        }

        // REF-039: scopes to publish, separated by spaces and/or commas; empty publishes nothing.
        var scopes = (section["Scopes"] ?? string.Empty)
            .Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new AuthenticationSettings(authority, audience, resource, requireHttps, skew, keyRefresh, unknownKeyRefresh, scopes);
    }

    private static int ReadInt(IConfigurationSection section, string key, int fallback, int min, int max)
    {
        if (section[key] is not { Length: > 0 } text)
        {
            return fallback;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw Invalid($"Authentication:{key}", $"must be a whole number from {min} to {max}");
    }

    private static string Required(IConfigurationSection section, string key) =>
        section[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw new InvalidOperationException($"Authentication:{key} is required and not set. The server does not start without it.");

    private static InvalidOperationException Invalid(string key, string rule) =>
        new($"{key} is invalid: {rule}.");
}
