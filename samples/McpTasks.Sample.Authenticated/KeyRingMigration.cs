using Microsoft.AspNetCore.DataProtection;

namespace McpTasks.Sample.Authenticated;

/// <summary>The sample's own part of the <c>migrate</c> command, after the library's schema.</summary>
/// <remarks>REF-024</remarks>
internal static partial class KeyRingMigration
{
    /// <summary>
    /// Creates the key store (a table) and the first key, so that instances starting together do not
    /// each create their own. Returns the exit code.
    /// </summary>
    public static async Task<int> RunAsync(IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(KeyRingMigration));
        try
        {
            await services.GetRequiredService<IKeyRingStore>().CreateStoreAsync(CancellationToken.None);

            // Protecting anything creates a key if the ring has none.
            services.GetRequiredService<IDataProtectionProvider>().CreateProtector("mcp-server.migrate").Protect([]);

            KeyRingReady(logger);
            return 0;
        }
#pragma warning disable CA1031 // A command reports every failure by its exit code.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            KeyRingFailed(logger, exception);
            return 1;
        }
    }

    [LoggerMessage(1, LogLevel.Information, "The Data Protection key ring is ready.")]
    private static partial void KeyRingReady(ILogger logger);

    [LoggerMessage(2, LogLevel.Error, "Preparing the Data Protection key ring failed.")]
    private static partial void KeyRingFailed(ILogger logger, Exception exception);
}
