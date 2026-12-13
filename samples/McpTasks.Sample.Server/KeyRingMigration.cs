using Microsoft.AspNetCore.DataProtection;

namespace McpTasks.Sample.Server;

/// <summary>The sample's own part of the <c>migrate</c> command, after the library's schema.</summary>
internal static class KeyRingMigration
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

            logger.KeyRingReady();
            return 0;
        }
#pragma warning disable CA1031 // A command reports every failure by its exit code.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.KeyRingFailed(exception);
            return 1;
        }
    }
}
