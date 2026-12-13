using McpTasks.Conformance.Harness;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace McpTasks.Conformance;

/// <summary>
/// The fixture for McpTasks with any provider: it registers <c>WithDurableTasks</c> with shortened
/// timers, an <see cref="IMcpTaskOwnerResolver"/> that returns <see cref="ConformanceCaller.Of"/>, and, by
/// default, request protection: a Data Protection key ring and application name shared by the fixture's
/// instances, and <c>UseDataProtection()</c>, so the suite runs the encrypted request path. Override
/// <see cref="UseRequestProtection"/> to return <see langword="false"/> to run without a protector (stored
/// requests stay plain JSON; the same assertions hold). A fixture of your own needs nothing extra without a
/// protector; with <c>UseDataProtection()</c> it needs <c>AddDataProtection()</c>, one shared key ring and
/// the same application name on every instance (HST-040, HST-041).
/// </summary>
public abstract class DurableTasksFixture : McpTaskStoreFixture
{
    // The one origin the suite's instances allow (PRO-060).
    internal const string AllowedOrigin = "https://allowed.conformance.test";

    private const string DataProtectionApplicationName = "McpTasks.Conformance";

    private readonly DirectoryInfo _keyRing = Directory.CreateTempSubdirectory("mcptasks-conformance-keys-");

    /// <inheritdoc />
    public sealed override bool SupportsSecondInstance => true;

    /// <inheritdoc />
    public sealed override void ConfigureServer(IMcpServerBuilder server, ConformanceInstance instance)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(instance);

        if (UseRequestProtection)
        {
            server.Services.AddDataProtection()
                .SetApplicationName(DataProtectionApplicationName)
                .PersistKeysToFileSystem(_keyRing);
        }

        server.Services.AddSingleton<IMcpTaskOwnerResolver, SuiteOwnerResolver>();
        server.WithDurableTasks(options =>
        {
            ApplySuiteOptions(options);
            if (UseRequestProtection)
            {
                options.UseDataProtection();
            }

            ConfigureOptions(options);

            // The tests depend on these two, so the instance decides them.
            options.TaskTtl = instance.TaskTtl;
            options.MaxConcurrentTasks = instance.MaxConcurrentTasks;
            options.PreStopEndpoint = UniquePreStopEndpoint();
            ConfigureProvider(options, instance);
        });

        ConfigureServices(server.Services, instance);
    }

    /// <summary>Cuts this instance off from the database until the next reset. Its process stays alive.</summary>
    /// <param name="instance">A running instance.</param>
    /// <param name="cancellationToken">Cancelled when the test run is cancelled.</param>
    public abstract ValueTask CrashAsync(ConformanceInstance instance, CancellationToken cancellationToken);

    /// <summary>
    /// Describes the stored state and the database sessions of the instances, to explain a cross-instance
    /// test that timed out. Appended to the failure message of the crash tests. Default: nothing.
    /// </summary>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>Plain text, or an empty string.</returns>
    public virtual ValueTask<string> DescribeStateAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(string.Empty);

    /// <inheritdoc />
    public override ValueTask DisposeAsync()
    {
        try
        {
            _keyRing.Delete(recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A temporary directory that cannot be removed does not fail the tests.
        }

        GC.SuppressFinalize(this);
        return base.DisposeAsync();
    }

    /// <summary>
    /// Whether the instances protect stored requests with Data Protection (<c>UseDataProtection()</c> and a
    /// shared key ring). Default <see langword="true"/>; return <see langword="false"/> to run the suite
    /// with no protector (HST-040).
    /// </summary>
    protected virtual bool UseRequestProtection => true;

    /// <summary>Selects the provider for this instance, e.g. <c>options.UsePostgreSql(...)</c>.</summary>
    /// <param name="options">The options of the instance.</param>
    /// <param name="instance">The instance being built.</param>
    protected abstract void ConfigureProvider(DurableTasksOptions options, ConformanceInstance instance);

    /// <summary>
    /// Changes the suite's timers. Runs after them and before <see cref="ConfigureProvider"/>; the
    /// library's guardrails still apply. <c>TaskTtl</c> and <c>MaxConcurrentTasks</c> are set from the
    /// <see cref="ConformanceInstance"/> afterwards.
    /// </summary>
    /// <param name="options">The options of an instance, or of the schema command.</param>
    protected virtual void ConfigureOptions(DurableTasksOptions options)
    {
    }

    /// <summary>
    /// Registers extra services for this instance, e.g. an <see cref="IMcpTaskSignalBroker"/> (broker
    /// mode, HST-045, HST-046). Runs once per instance, after <c>WithDurableTasks</c> is registered.
    /// Default: nothing.
    /// </summary>
    /// <param name="services">The services of the instance.</param>
    /// <param name="instance">The instance being built.</param>
    /// <remarks>CNF-014</remarks>
    protected virtual void ConfigureServices(IServiceCollection services, ConformanceInstance instance)
    {
    }

    /// <summary>Runs the server's <c>migrate</c> command with this provider selection.</summary>
    /// <param name="useProvider">Selects the provider, with a login that may create the schema.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <exception cref="InvalidOperationException">The command returned a non-zero exit code.</exception>
    protected async ValueTask ApplySchemaAsync(
        Action<DurableTasksOptions> useProvider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(useProvider);

        var log = new LogCapture();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        builder.Services.AddMcpServer().WithDurableTasks(options =>
        {
            ApplySuiteOptions(options);
            ConfigureOptions(options);
            useProvider(options);
        });

        using var host = builder.Build();
        var exitCode = await host.RunDurableTasksCommandAsync(["migrate"], cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"The migrate command returned {exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}."
                + Environment.NewLine + log);
        }
    }

    // The values of the contract's timer table (CNF-007).
    private static void ApplySuiteOptions(DurableTasksOptions options)
    {
        options.HeartbeatIntervalSeconds = 1;
        options.LeaseSeconds = 10;
        options.SelfFenceAfterSeconds = 7;
        options.InstanceLoopInterval = TimeSpan.FromMilliseconds(100);
        options.IdleClaimInterval = TimeSpan.FromMilliseconds(200);
        options.ReaperInterval = TimeSpan.FromMilliseconds(500);
        options.ReaperReconnectGrace = TimeSpan.FromSeconds(2);
        options.ReaperHeartbeatWindow = TimeSpan.FromSeconds(3);
        options.AdmissionStatisticsInterval = TimeSpan.FromMilliseconds(500);
        options.StatusMessageInterval = TimeSpan.FromMilliseconds(500);
        // A fleet seconds old has claimed little in the 15-minute window, so its estimated wait is huge
        // (PRO-004). No test makes this many claims: the estimate stays unknown and refuses no call.
        options.AdmissionMinClaims = int.MaxValue;
        options.GetRateLimitPerSecond = 1000;
        options.GetRateLimitBurst = 1000;
        options.MainPoolMax = 20;
        options.TerminationGracePeriodSeconds = 2;
        options.DrainSafetyMargin = TimeSpan.FromSeconds(2);
        options.AllowedOrigins.Add(AllowedOrigin);
    }

    // Every instance of one test process has the same application name, so the default would collide.
    private static string UniquePreStopEndpoint()
    {
        var name = "mct-" + Guid.NewGuid().ToString("N")[..16];
        return OperatingSystem.IsWindows() ? name : Path.Combine(Path.GetTempPath(), name + ".sock");
    }

    private sealed class SuiteOwnerResolver : IMcpTaskOwnerResolver
    {
        public ValueTask<McpTaskOwner> ResolveOwnerAsync(MessageContext context, CancellationToken cancellationToken)
        {
            var owner = ConformanceCaller.Of(context);
            return owner.Subject switch
            {
                ResolverFaults.ProtocolErrorSubject => throw new McpProtocolException(
                    ResolverFaults.ProtocolErrorMessage, ResolverFaults.ProtocolErrorCode),
                ResolverFaults.FailureSubject => throw new InvalidOperationException(ResolverFaults.FailureDetail),
                _ => ValueTask.FromResult(owner),
            };
        }
    }
}
