using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Hosting.Health;
using McpTasks.Durable.Hosting.Options;
using McpTasks.Durable.Hosting.PreStop;
using McpTasks.Durable.Protocol.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.Registration;

/// <summary>The DI wiring behind <c>WithDurableTasks</c>.</summary>
/// <remarks>HST-001, HST-005</remarks>
internal static class DurableTasksRegistration
{
    private const string ConfigurationSection = "Tasks";

    public static void Add(IMcpServerBuilder builder, Action<DurableTasksOptions> configure)
    {
        var services = builder.Services;

        // HST-005: a repeat call only adds its delegate. Binding configuration again here would let
        // it override the earlier delegates.
        if (services.Any(static service => service.ServiceType == typeof(Marker)))
        {
            services.Configure(configure);
            return;
        }

        services.AddSingleton<Marker>();
        services.AddLogging();
        services.AddOptions<DurableTasksOptions>()
            .BindConfiguration(ConfigurationSection)
            .Configure(configure)
            .ValidateOnStart();

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPostConfigureOptions<DurableTasksOptions>, DurableTasksOptionsDefaults>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<DurableTasksOptions>, DurableTasksOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);

        // HST-004: reading the options validates them, so a missing provider fails here with the
        // validator's message, whoever asks first.
        services.TryAddSingleton<ITaskStorageProvider>(static provider =>
            provider.GetRequiredService<IOptions<DurableTasksOptions>>().Value
                .StorageProviderFactory!(provider));

        // HST-030: a resolver the host registers before this call is kept; one added after it wins.
        services.TryAddSingleton<IMcpTaskOwnerResolver, DefaultTaskOwnerResolver>();

        // HST-040, HST-041: Protocol reads the optional IMcpTaskRequestProtector from DI. A protector the
        // host registers, before or after this call, wins; else UseDataProtection() builds one; else null.
        services.TryAddSingleton<IMcpTaskRequestProtector>(static provider =>
        {
            if (!provider.GetRequiredService<IOptions<DurableTasksOptions>>().Value.DataProtectionRequested)
            {
                return null!;
            }

            var dataProtection = provider.GetService<IDataProtectionProvider>()
                ?? throw new InvalidOperationException(
                    "DurableTasksOptions.UseDataProtection() needs ASP.NET Core Data Protection, but no " +
                    "IDataProtectionProvider is registered. Call services.AddDataProtection() (with a key ring " +
                    "all instances share), or register an IMcpTaskRequestProtector.");
            return new DataProtectionRequestProtector(dataProtection);
        });

        services.AddMcpTasksTelemetry();
        services.AddMcpTasksStorage();
        services.AddMcpTasksExecution();
        builder.AddMcpTasksProtocol();

        // HST-039: Protocol checks the Origin header (PRO-060) against what the host allows.
        services.AddOptions<OriginCheckOptions>()
            .Configure<IOptions<DurableTasksOptions>>(static (origins, options) =>
            {
                foreach (var origin in options.Value.AllowedOrigins)
                {
                    origins.AllowedOrigins.Add(origin);
                }
            });

        // Checks in StartingAsync, before any StartAsync, so before the instance registers.
        services.AddSingleton<StartupState>();
        services.AddHostedService<DurableTasksStartupCheck>();

        // Before the control plane, so that it stops after it: prestop is answered during the drain.
        services.AddHostedService<PreStopListener>();
        services.AddMcpTasksControlPlane();

        services.AddHealthChecks().AddDurableTasksChecks();
    }

    /// <summary>Present in the services once the first call has registered everything.</summary>
    private sealed class Marker;
}
