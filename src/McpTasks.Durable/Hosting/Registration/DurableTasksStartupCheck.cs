using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.Registration;

/// <summary>
/// The startup guardrails: the Data Protection key ring, the shutdown timeout, the schema version
/// and the provider's checks. They run in <see cref="StartingAsync"/>, which the host completes for
/// every service before any <c>StartAsync</c>, so before the instance registers.
/// </summary>
/// <remarks>HST-014, HST-015, HST-022, HST-023, HST-043, HST-044</remarks>
internal sealed partial class DurableTasksStartupCheck(
    ITaskStorageProvider provider,
    IServiceProvider services,
    IOptions<DurableTasksOptions> options,
    StartupState state,
    ILogger<DurableTasksStartupCheck> logger) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        CheckRequestProtection();
        CheckOwnerScope();
        CheckShutdownTimeout();
        await CheckSchemaVersionAsync(cancellationToken).ConfigureAwait(false);
        await RunProviderChecksAsync(cancellationToken).ConfigureAwait(false);
        state.MarkChecksPassed();
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <remarks>HST-014, HST-043</remarks>
    private void CheckRequestProtection()
    {
        // Resolving builds the Data Protection protector, so a missing IDataProtectionProvider fails here.
        switch (services.GetService<IMcpTaskRequestProtector>())
        {
            case null:
                LogUnencryptedRequests(logger);
                break;
            case DataProtectionRequestProtector:
                CheckKeyRing();
                break;
        }
    }

    /// <remarks>HST-044</remarks>
    private void CheckOwnerScope()
    {
        if (options.Value.SharedOwnerName is not null
            && services.GetService<IMcpTaskOwnerResolver>() is DefaultTaskOwnerResolver)
        {
            LogSharedOwner(logger);
        }
    }

    /// <remarks>HST-014</remarks>
    private void CheckKeyRing()
    {
        if (services.GetService<IHostEnvironment>()?.IsDevelopment() == true)
        {
            return;
        }

        // No repository configured means Data Protection picks its per-machine default.
        if (services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository is null)
        {
            throw new InvalidOperationException(
                "Data Protection uses its default per-machine key ring, so another instance cannot " +
                "decrypt the requests this one stores. Configure a key ring that all instances share " +
                "(AddDataProtection().PersistKeysTo...) and the same application name on each " +
                "(SetApplicationName). Only the Development environment may use the default.");
        }
    }

    /// <remarks>HST-015</remarks>
    private void CheckShutdownTimeout()
    {
        var shutdownTimeout = services.GetService<IOptions<HostOptions>>()?.Value.ShutdownTimeout;
        var gracePeriod = TimeSpan.FromSeconds(options.Value.TerminationGracePeriodSeconds);

        if (shutdownTimeout is { } timeout && timeout != Timeout.InfiniteTimeSpan && timeout < gracePeriod)
        {
            LogShortShutdownTimeout(logger, timeout, gracePeriod);
        }
    }

    /// <remarks>HST-022</remarks>
    private async Task CheckSchemaVersionAsync(CancellationToken cancellationToken)
    {
        var actual = await provider.GetSchemaVersionAsync(cancellationToken).ConfigureAwait(false);
        var expected = provider.ExpectedSchemaVersion;

        if (actual is null || actual < expected)
        {
            var found = actual is null ? "has no McpTasks schema" : $"has McpTasks schema version {actual}";

            throw new InvalidOperationException(
                $"The database {found}; this server needs version {expected} or newer. Run the server's " +
                "`migrate` command (for example /app/mcp-server migrate) with a login that may create " +
                "the schema, then start the server again.");
        }
    }

    /// <remarks>HST-023</remarks>
    private async Task RunProviderChecksAsync(CancellationToken cancellationToken)
    {
        var findings = await provider.RunStartupChecksAsync(cancellationToken).ConfigureAwait(false);

        var errors = new List<string>();
        foreach (var finding in findings)
        {
            if (finding.Severity == StartupCheckSeverity.Warning)
            {
                LogStartupWarning(logger, finding.Message);
            }
            else
            {
                errors.Add(finding.Message);
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "McpTasks startup checks failed: " + string.Join(" ", errors));
        }
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "HostOptions.ShutdownTimeout ({ShutdownTimeout}) is shorter than the termination grace " +
            "period ({GracePeriod}, Tasks:TerminationGracePeriodSeconds): the host may stop before the " +
            "drain has finished.")]
    private static partial void LogShortShutdownTimeout(ILogger logger, TimeSpan shutdownTimeout, TimeSpan gracePeriod);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "Stored task requests (tool name, arguments, owner) are not encrypted: no request protector " +
            "is in use (DD-12). Call UseDataProtection() on the options or register an " +
            "IMcpTaskRequestProtector to protect them.")]
    private static partial void LogUnencryptedRequests(ILogger logger);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Warning,
        Message = "OwnerShared is in use: every caller who can reach this server can see and cancel every task.")]
    private static partial void LogSharedOwner(ILogger logger);

    [LoggerMessage(EventId = 2,Level = LogLevel.Warning, Message = "McpTasks startup check: {Finding}")]
    private static partial void LogStartupWarning(ILogger logger, string finding);
}
