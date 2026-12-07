using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.PreStop;

/// <summary>The <c>migrate</c> and <c>prestop</c> commands. Neither starts the host.</summary>
/// <remarks>HST-035, HST-036, HST-033</remarks>
internal static partial class ServerCommands
{
    private const int Success = 0;
    private const int Failure = 1;

    private static readonly TimeSpan AcknowledgementLimit = TimeSpan.FromSeconds(5);

    public static async Task<int?> RunAsync(IHost host, string[] args, CancellationToken cancellationToken) =>
        args switch
        {
            ["migrate", ..] => await MigrateAsync(host.Services, cancellationToken).ConfigureAwait(false),
            ["prestop", ..] => await PreStopAsync(host.Services, cancellationToken).ConfigureAwait(false),
            _ => null,
        };

    /// <remarks>HST-036</remarks>
    private static async Task<int> MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var logger = CreateLogger(services);
        try
        {
            var provider = services.GetRequiredService<ITaskStorageProvider>();
            await provider.ApplySchemaAsync(cancellationToken).ConfigureAwait(false);
            LogMigrated(logger, provider.Name, provider.ExpectedSchemaVersion);
            return Success;
        }
        catch (Exception exception)
        {
            LogMigrateFailed(logger, exception);
            return Failure;
        }
    }

    /// <remarks>HST-033</remarks>
    private static async Task<int> PreStopAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var logger = CreateLogger(services);
        try
        {
            var options = services.GetRequiredService<IOptions<DurableTasksOptions>>().Value;
            var time = services.GetRequiredService<TimeProvider>();
            var endpoint = PreStopChannel.ResolveEndpoint(options, services.GetRequiredService<IHostEnvironment>());

            using (var limit = new CancellationTokenSource(AcknowledgementLimit, time))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken))
            {
                try
                {
                    await PreStopChannel.RequestDrainAsync(endpoint, linked.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogNotAcknowledged(logger, endpoint, exception);
                    return Failure;
                }
            }

            var delay = TimeSpan.FromSeconds(options.PreStopDelaySeconds);
            LogAcknowledged(logger, delay);
            await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            return Success;
        }
        catch (Exception exception)
        {
            LogPreStopFailed(logger, exception);
            return Failure;
        }
    }

    private static ILogger CreateLogger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger("McpTasks.Durable.Commands");

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "migrate: the {Provider} schema is at version {Version} or newer.")]
    private static partial void LogMigrated(ILogger logger, string provider, int version);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "migrate failed.")]
    private static partial void LogMigrateFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Error,
        Message = "prestop: no server acknowledged on '{Endpoint}' within 5 s.")]
    private static partial void LogNotAcknowledged(ILogger logger, string endpoint, Exception exception);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Information,
        Message = "prestop: the server is draining. Waiting {Delay}.")]
    private static partial void LogAcknowledged(ILogger logger, TimeSpan delay);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "prestop failed.")]
    private static partial void LogPreStopFailed(ILogger logger, Exception exception);
}
