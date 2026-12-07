using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Telemetry.Metrics;

/// <summary>
/// Reads the provider diagnostics in the background and supplies them to
/// <c>mcptasks.db.cleanup_debt</c> and <c>mcptasks.db.oldest_xact_age</c>, so that metric collection
/// never does I/O. Does nothing when no provider is registered.
/// </summary>
/// <remarks>TEL-007, TEL-011</remarks>
internal sealed partial class StorageDiagnosticsReader(
    IMcpTasksMetrics metrics,
    ILogger<StorageDiagnosticsReader> logger,
    ITaskStorageProvider? provider = null,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private volatile StorageDiagnostics? _latest;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (provider is null)
        {
            return;
        }

        // Host startup must not wait for the first read, whatever the driver does synchronously.
        await Task.Yield();

        metrics.ObserveStorageDiagnostics(provider.Name, () => _latest);

        var time = timeProvider ?? TimeProvider.System;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _latest = await provider.GetDiagnosticsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // An old value would look current, so report nothing until a read succeeds.
                _latest = null;
                ReadFailed(logger, exception);
            }

            await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the storage diagnostics failed.")]
    private static partial void ReadFailed(ILogger logger, Exception exception);
}
