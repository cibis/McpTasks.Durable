using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Tests.Hosting;

/// <summary>What a test changes about the host before it is built.</summary>
internal sealed class HostingSetup
{
    public string Environment { get; set; } = Environments.Development;

    public string ApplicationName { get; set; } = "tests-" + Guid.NewGuid().ToString("N")[..12];

    public Dictionary<string, string?> Configuration { get; } = [];

    /// <summary>The delegate of <c>WithDurableTasks</c>, after the harness's own settings.</summary>
    public Action<DurableTasksOptions> Options { get; set; } = static _ => { };

    /// <summary>Whether the fake provider is selected.</summary>
    public bool WithProvider { get; set; } = true;

    /// <summary>
    /// Whether the harness gives the host a termination grace period of 0, so that a stop is quick,
    /// and its own prestop endpoint. Off for a test of the options themselves.
    /// </summary>
    public bool QuickStop { get; set; } = true;

    /// <summary>Whether keys stay in memory, so that no test writes to the machine's key store.</summary>
    public bool EphemeralKeys { get; set; } = true;

    /// <summary>Whether the host calls <c>AddDataProtection()</c> (with the default store when keys are not ephemeral).</summary>
    public bool AddDataProtection { get; set; } = true;

    /// <summary>Whether the options call <c>UseDataProtection()</c>, the key-ring protector (HST-041).</summary>
    public bool UseDataProtection { get; set; } = true;

    public Action<IMcpServerBuilder> BeforeDurableTasks { get; set; } = static _ => { };

    public Action<IMcpServerBuilder> AfterDurableTasks { get; set; } = static _ => { };

    /// <summary>Registrations after everything else, for replacing one.</summary>
    public Action<IServiceCollection> Services { get; set; } = static _ => { };
}

/// <summary>
/// A host that calls <c>WithDurableTasks</c>, with a fake provider and fake control statements, so
/// that it starts and stops without a database. Time is real.
/// </summary>
internal sealed class HostingHarness : IAsyncDisposable
{
    private bool _started;

    public HostingHarness(Action<HostingSetup>? configure = null)
    {
        var setup = new HostingSetup();
        configure?.Invoke(setup);

        Time = new FakeTimeProvider();
        Log = new CallLog(Time);
        Provider = new FakeStorageProvider(Log);
        Control = new FakeControlStatements(Log);
        Logs = new FakeLoggerProvider();
        // A bare name is a pipe name on Windows; elsewhere it would resolve against the working
        // directory (the long build output), so use a short absolute path in the temp directory.
        var endpointName = "mcptasks-test-" + Guid.NewGuid().ToString("N")[..12];
        Endpoint = OperatingSystem.IsWindows() ? endpointName : Path.Combine(Path.GetTempPath(), endpointName);
        ReadWhatWasEnqueued();

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = setup.Environment,
            ApplicationName = setup.ApplicationName,
        });
        builder.Configuration.AddInMemoryCollection(setup.Configuration);
        builder.Logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace);

        var server = builder.Services.AddMcpServer()
            .WithTools([ModelContextProtocol.Server.McpServerTool.Create(
                () => "done",
                new ModelContextProtocol.Server.McpServerToolCreateOptions { Name = "work" })]);
        if (setup.AddDataProtection)
        {
            var dataProtection = builder.Services.AddDataProtection();
            if (setup.EphemeralKeys)
            {
                dataProtection.UseEphemeralDataProtectionProvider();
            }
        }

        setup.BeforeDurableTasks(server);
        server.WithDurableTasks(options =>
        {
            if (setup.WithProvider)
            {
                options.StorageProviderFactory = _ => Provider;
            }

            if (setup.QuickStop)
            {
                options.TerminationGracePeriodSeconds = 0;
                options.PreStopEndpoint = Endpoint;
            }

            if (setup.UseDataProtection)
            {
                options.UseDataProtection();
            }

            setup.Options(options);
        });
        setup.AfterDurableTasks(server);
        builder.Services.Replace(ServiceDescriptor.Singleton<IControlStatements>(Control));
        builder.Services.Replace(ServiceDescriptor.Singleton<ITaskStatements>(new FakeTaskStatements(Log)));
        setup.Services(builder.Services);

        Descriptors = builder.Services;
        App = builder.Build();
    }

    public FakeTimeProvider Time { get; }

    public CallLog Log { get; }

    public FakeStorageProvider Provider { get; }

    public FakeControlStatements Control { get; }

    public FakeLoggerProvider Logs { get; }

    /// <summary>The prestop endpoint of a host with <see cref="HostingSetup.QuickStop"/>.</summary>
    public string Endpoint { get; }

    public IServiceCollection Descriptors { get; }

    public IHost App { get; }

    public IServiceProvider Services => App.Services;

    public DurableTasksOptions Options => Services.GetRequiredService<IOptions<DurableTasksOptions>>().Value;

    /// <summary>As a database would: the read finds an enqueued task, queued, for its owner.</summary>
    private void ReadWhatWasEnqueued()
    {
        var tasks = new System.Collections.Concurrent.ConcurrentDictionary<Guid, NewTask>();
        Provider.OnEnqueue = task =>
        {
            tasks[task.TaskId] = task;
            return Task.CompletedTask;
        };
        Provider.OnRead = (taskId, issuer, subject) =>
        {
            if (!tasks.TryGetValue(taskId, out var task)
                || task.OwnerIssuer != issuer
                || task.OwnerSubject != subject)
            {
                return null;
            }

            var created = DateTimeOffset.UnixEpoch;
            return new ActiveTaskSnapshot(new ActiveTaskRow(
                taskId,
                issuer,
                subject,
                ActiveTaskStatus.Queued,
                null,
                task.ToolName,
                task.ToolVersion,
                task.Request,
                null,
                created,
                null,
                created,
                created + task.Ttl));
        };
    }

    public async Task StartAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await App.StartAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        _started = true;
    }

    /// <summary>Waits, in real time and bounded, for something the host does.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (started.Elapsed > TimeSpan.FromSeconds(20))
            {
                throw new TimeoutException($"Never happened: {what}.");
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_started)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await App.StopAsync(stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException
                || (exception is AggregateException aggregate
                    && aggregate.InnerExceptions.All(e => e is OperationCanceledException)))
            {
                // A drain window longer than the test is cut short.
            }
        }

        if (App is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
        else
        {
            App.Dispose();
        }
    }
}
