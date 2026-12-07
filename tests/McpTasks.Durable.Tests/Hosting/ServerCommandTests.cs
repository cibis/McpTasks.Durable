using System.Diagnostics;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Hosting;

public sealed class ServerCommandTests
{
    private static Task<int?> RunAsync(HostingHarness harness, params string[] args) =>
        harness.App.RunDurableTasksCommandAsync(args, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(40), TestContext.Current.CancellationToken);

    /// <summary>The process that runs <c>prestop</c> beside a server using this endpoint.</summary>
    private static HostingHarness Command(string endpoint, int delaySeconds = 0) =>
        new(setup => setup.Options = o =>
        {
            o.PreStopEndpoint = endpoint;
            o.PreStopDelaySeconds = delaySeconds;
        });

    private static IDrainControl DrainOf(HostingHarness harness) =>
        harness.Services.GetRequiredService<IDrainControl>();

    private static bool Listening(string applicationName) => OperatingSystem.IsWindows()
        ? Directory.GetFiles(@"\\.\pipe\").Any(
            p => p.EndsWith("mcptasks-" + applicationName, StringComparison.Ordinal))
        : File.Exists(Path.Combine(Path.GetTempPath(), $"mcptasks-{applicationName}.sock"));

    private static bool HasErrorLog(HostingHarness harness) =>
        harness.Logs.Entries.Any(e => e.Level >= LogLevel.Error);

    private static void AssertNotStarted(HostingHarness harness, StartProbe probe)
    {
        Assert.False(probe.Started);
        Assert.Equal(0, harness.Log.Count(Calls.Register));
        Assert.Equal(0, harness.Log.Count(Calls.SchemaVersion));
        Assert.Equal(0, harness.Log.Count(Calls.StartupChecks));
    }

    [Theory]
    [Trait("Req", "HST-035")]
    [InlineData]
    [InlineData("serve")]
    [InlineData("--urls", "http://127.0.0.1:0")]
    [InlineData("Migrate")]
    [InlineData("PreStop")]
    [InlineData("serve", "migrate")]
    [InlineData("--migrate")]
    public async Task Command_AnyOtherFirstArgument_DoesNothingAndReturnsNull(params string[] args)
    {
        var probe = new StartProbe();
        await using var harness = new HostingHarness(
            setup => setup.Services = services => services.AddSingleton<IHostedService>(probe));

        var exitCode = await RunAsync(harness, args);

        Assert.Null(exitCode);
        Assert.Equal(0, harness.Log.Count(Calls.ApplySchema));
        AssertNotStarted(harness, probe);
    }

    [Fact]
    [Trait("Req", "HST-035")]
    [Trait("Req", "HST-036")]
    public async Task Migrate_Succeeds_AppliesTheSchemaWithoutStartingTheHost()
    {
        var probe = new StartProbe();
        await using var harness = new HostingHarness(
            setup => setup.Services = services => services.AddSingleton<IHostedService>(probe));
        harness.Provider.OnGetSchemaVersion = () => null;

        var exitCode = await RunAsync(harness, "migrate");

        Assert.Equal(0, exitCode);
        Assert.Equal(1, harness.Log.Count(Calls.ApplySchema));
        AssertNotStarted(harness, probe);
    }

    [Theory]
    [Trait("Req", "HST-036")]
    [InlineData("schema-fails")]
    [InlineData("invalid-options")]
    [InlineData("no-provider")]
    public async Task Migrate_Fails_LogsAndReturnsNonZero(string failure)
    {
        var probe = new StartProbe();
        await using var harness = new HostingHarness(setup =>
        {
            setup.WithProvider = failure != "no-provider";
            if (failure == "invalid-options")
            {
                setup.Options = o => o.LeaseSeconds = 1;
            }

            setup.Services = services => services.AddSingleton<IHostedService>(probe);
        });
        if (failure == "schema-fails")
        {
            harness.Provider.OnApplySchema = () => Task.FromException(new FakeDbException("no permission"));
        }

        var exitCode = await RunAsync(harness, "migrate");

        Assert.NotNull(exitCode);
        Assert.NotEqual(0, exitCode);
        Assert.True(HasErrorLog(harness));
        Assert.Equal(failure == "schema-fails" ? 1 : 0, harness.Log.Count(Calls.ApplySchema));
        AssertNotStarted(harness, probe);
    }

    [Fact]
    [Trait("Req", "HST-033")]
    [Trait("Req", "HST-035")]
    [Trait("Req", "HST-037")]
    public async Task PreStop_ServerRunning_StartsItsDrainAndReturnsZero()
    {
        await using var server = new HostingHarness();
        await server.StartAsync();
        var probe = new StartProbe();
        await using var command = new HostingHarness(setup =>
        {
            setup.Options = o =>
            {
                o.PreStopEndpoint = server.Endpoint;
                o.PreStopDelaySeconds = 0;
            };
            setup.Services = services => services.AddSingleton<IHostedService>(probe);
        });
        Assert.Null(DrainOf(server).DrainDeadline);

        var exitCode = await RunAsync(command, "prestop");

        Assert.True(
            exitCode == 0,
            string.Join(
                "\n",
                server.Logs.Entries.Concat(command.Logs.Entries)
                    .Where(e => e.Level >= LogLevel.Warning)
                    .Select(e => $"{e.Level}: {e.Message} {e.Exception?.Message}")));
        await HostingHarness.UntilAsync(() => DrainOf(server).DrainDeadline is not null, "the drain");
        AssertNotStarted(command, probe);
    }

    [Fact]
    [Trait("Req", "HST-033")]
    public async Task PreStop_ServerAlreadyDraining_AcknowledgesAgain()
    {
        await using var server = new HostingHarness();
        await server.StartAsync();
        await using var command = Command(server.Endpoint);
        Assert.Equal(0, await RunAsync(command, "prestop"));

        var exitCode = await RunAsync(command, "prestop");

        Assert.Equal(0, exitCode);
    }

    [Fact]
    [Trait("Req", "HST-033")]
    public async Task PreStop_Acknowledged_WaitsTheDelay()
    {
        await using var server = new HostingHarness();
        await server.StartAsync();
        await using var command = Command(server.Endpoint, delaySeconds: 2);
        var watch = Stopwatch.StartNew();

        var exitCode = await RunAsync(command, "prestop");

        Assert.Equal(0, exitCode);
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(1.9), watch.Elapsed.ToString());
    }

    [Fact]
    [Trait("Req", "HST-033")]
    public async Task PreStop_NoServer_FailsWithoutWaitingTheDelay()
    {
        await using var command = Command("mcptasks-nobody-" + Guid.NewGuid().ToString("N"), delaySeconds: 600);
        var watch = Stopwatch.StartNew();

        var exitCode = await RunAsync(command, "prestop");

        Assert.NotNull(exitCode);
        Assert.NotEqual(0, exitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), watch.Elapsed.ToString());
        Assert.True(HasErrorLog(command));
    }

    [Fact]
    [Trait("Req", "HST-033")]
    public async Task PreStop_InvalidOptions_FailsWithoutThrowing()
    {
        await using var server = new HostingHarness();
        await server.StartAsync();
        await using var command = Command(server.Endpoint, delaySeconds: -1);

        var exitCode = await RunAsync(command, "prestop");

        Assert.NotNull(exitCode);
        Assert.NotEqual(0, exitCode);
        Assert.True(HasErrorLog(command));
        Assert.Null(DrainOf(server).DrainDeadline);
    }

    [Fact]
    [Trait("Req", "HST-033")]
    public async Task Startup_NegativePreStopDelay_Fails()
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.PreStopDelaySeconds = -1);

        await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);
    }

    [Fact]
    [Trait("Req", "HST-037")]
    [Trait("Req", "HST-033")]
    public async Task PreStop_EndpointNotSet_IsDerivedFromTheApplicationName()
    {
        var name = "tests-" + Guid.NewGuid().ToString("N")[..12];
        void Configure(HostingSetup setup)
        {
            setup.ApplicationName = name;
            setup.QuickStop = false;
            setup.Options = o =>
            {
                o.TerminationGracePeriodSeconds = 0;
                o.PreStopDelaySeconds = 0;
            };
        }

        await using var server = new HostingHarness(Configure);
        await using var command = new HostingHarness(Configure);
        await using var stranger = new HostingHarness(setup =>
        {
            Configure(setup);
            setup.ApplicationName = name + "-other";
        });
        Assert.False(Listening(name));
        await server.StartAsync();
        Assert.True(Listening(name));

        var other = await RunAsync(stranger, "prestop");
        Assert.Null(DrainOf(server).DrainDeadline);
        var same = await RunAsync(command, "prestop");

        Assert.NotEqual(0, other);
        Assert.Equal(0, same);
    }

    [Fact]
    [Trait("Req", "HST-037")]
    public async Task Server_AfterTheHostStopped_NoLongerListens()
    {
        await using var server = new HostingHarness();
        await server.StartAsync();
        await server.App.StopAsync(TestContext.Current.CancellationToken);
        await using var command = Command(server.Endpoint);

        var exitCode = await RunAsync(command, "prestop");

        Assert.NotEqual(0, exitCode);
    }

    [Fact]
    [Trait("Req", "HST-037")]
    public async Task Server_DrainingBecauseTheHostStops_StillAcknowledges()
    {
        await using var server = new HostingHarness(
            setup => setup.Options = o => o.TerminationGracePeriodSeconds = 60);
        await server.StartAsync();
        var state = server.Services.GetRequiredService<IInstanceState>();
        await HostingHarness.UntilAsync(() => state.IsActive, "the registration");
        using var cut = new CancellationTokenSource();
        var stop = server.App.StopAsync(cut.Token);
        await HostingHarness.UntilAsync(() => state.IsDraining, "the drain");
        await using var command = Command(server.Endpoint);

        var exitCode = await RunAsync(command, "prestop");
        var stillStopping = !stop.IsCompleted;
        await cut.CancelAsync();
        try
        {
            await stop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or AggregateException)
        {
            // The test cuts the drain short.
        }

        Assert.True(stillStopping);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    [Trait("Req", "HST-037")]
    public async Task Server_EndpointAlreadyInUse_WarnsAndStarts()
    {
        await using var first = new HostingHarness();
        await first.StartAsync();
        await using var second = new HostingHarness(
            setup => setup.Options = o => o.PreStopEndpoint = first.Endpoint);

        await second.StartAsync();

        await HostingHarness.UntilAsync(
            () => second.Logs.Entries.Any(e => e.Level == LogLevel.Warning), "the warning");
        await using var command = Command(first.Endpoint);
        Assert.Equal(0, await RunAsync(command, "prestop"));
        await HostingHarness.UntilAsync(() => DrainOf(first).DrainDeadline is not null, "the drain");
        Assert.Null(DrainOf(second).DrainDeadline);
    }

    private sealed class StartProbe : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
