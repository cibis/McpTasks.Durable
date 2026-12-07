using Azure.Identity;
using Microsoft.AspNetCore.DataProtection;

namespace McpTasks.Sample.Authenticated;

/// <summary>
/// Optionally protects the Data Protection key ring with an Azure Key Vault key (REF-026 to REF-028).
/// Authentication to Key Vault is the managed identity or the developer's own sign-in; no secret is read.
/// </summary>
internal static partial class KeyRingProtection
{
    private const string KeyIdSetting = "Sample:DataProtection:KeyVaultKeyId";

    /// <summary>Wraps the key ring with the configured Key Vault key. Returns false when none is configured.</summary>
    /// <exception cref="InvalidOperationException">The key identifier is malformed (REF-027).</exception>
    public static bool Apply(IDataProtectionBuilder dataProtection, IConfiguration configuration)
    {
        var keyId = configuration[KeyIdSetting];
        if (string.IsNullOrWhiteSpace(keyId))
        {
            return false;
        }

        var segments = Uri.TryCreate(keyId.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsolutePath.Trim('/').Split('/')
            : [];
        if (segments.Length is not (2 or 3) || !segments[0].Equals("keys", StringComparison.OrdinalIgnoreCase)
            || segments.Any(s => s.Length == 0))
        {
            throw new InvalidOperationException(
                $"{KeyIdSetting} must be an absolute https URI of the form https://<vault>.vault.azure.net/keys/<name>[/<version>].");
        }

        var options = new DefaultAzureCredentialOptions();
        if (configuration["Sample:DataProtection:ManagedIdentityClientId"] is { } clientId
            && !string.IsNullOrWhiteSpace(clientId))
        {
            options.ManagedIdentityClientId = clientId.Trim();
        }

        dataProtection.ProtectKeysWithAzureKeyVault(uri!, new DefaultAzureCredential(options));
        return true;
    }

    [LoggerMessage(3, LogLevel.Warning,
        "The Data Protection key ring is not protected at rest. Set Sample:DataProtection:KeyVaultKeyId.")]
    public static partial void KeyRingNotProtected(this ILogger logger);
}
