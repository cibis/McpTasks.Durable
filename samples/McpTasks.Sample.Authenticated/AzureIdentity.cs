using Azure.Core;
using Azure.Identity;

namespace McpTasks.Sample.Authenticated;

/// <summary>
/// The Microsoft Entra identity the sample uses for the Service Bus broker: the managed identity or
/// the developer's own sign-in. No secret is read from configuration.
/// </summary>
/// <remarks>REF-040</remarks>
internal static class AzureIdentity
{
    /// <summary>
    /// <c>DefaultAzureCredential</c>, with <c>Sample:ManagedIdentityClientId</c> as the user-assigned
    /// managed identity when it is not blank.
    /// </summary>
    public static TokenCredential Credential(IConfiguration configuration)
    {
        var options = new DefaultAzureCredentialOptions();
        if (configuration["Sample:ManagedIdentityClientId"] is { } clientId && !string.IsNullOrWhiteSpace(clientId))
        {
            options.ManagedIdentityClientId = clientId.Trim();
        }

        return new DefaultAzureCredential(options);
    }
}
