using Azure.Core;
using Azure.Identity;

namespace McpTasks.Durable.AzureServiceBus.Tests.Infrastructure;

/// <summary>
/// The Service Bus namespace the tests run against, from the environment. Without
/// <c>MCPTASKS_SERVICEBUS_NAMESPACE</c> every test is skipped: the broker is tested on Azure only.
/// </summary>
internal static class ServiceBusEnvironment
{
    public const string NamespaceVariable = "MCPTASKS_SERVICEBUS_NAMESPACE";

    public const string SkipReason =
        "Azure only: set " + NamespaceVariable + " (fully qualified Service Bus namespace with the queues " +
        "'work' and 'signals') and sign in with az login to run the Service Bus broker tests.";

    private static readonly Lazy<TokenCredential> SharedCredential = new(() => new DefaultAzureCredential());

    public static string? Namespace =>
        Environment.GetEnvironmentVariable(NamespaceVariable) is { Length: > 0 } value ? value : null;

    public static bool IsConfigured => Namespace is not null;

    /// <summary>The az login identity; no keys.</summary>
    public static TokenCredential Credential => SharedCredential.Value;

    /// <summary>Skips the calling test when no namespace is configured.</summary>
    public static string RequireNamespace()
    {
        Assert.SkipUnless(IsConfigured, SkipReason);
        return Namespace!;
    }
}
