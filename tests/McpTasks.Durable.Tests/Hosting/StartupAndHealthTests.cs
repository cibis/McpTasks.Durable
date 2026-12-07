using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Tests.Hosting;

public sealed class StartupAndHealthTests
{
    private static async Task<HealthStatus> CheckAsync(HostingHarness harness, string tag)
    {
        var report = await harness.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(
            registration => registration.Tags.Contains(tag), TestContext.Current.CancellationToken);
        Assert.Single(report.Entries);
        return report.Status;
    }

    /// <summary>A host that is not started, whose instance state and clock the test sets.</summary>
    private static HostingHarness WithState(
        ControlledState state, FakeTimeProvider time, int heartbeatSeconds = 5) => new(setup =>
    {
        setup.Options = o =>
        {
            o.HeartbeatIntervalSeconds = heartbeatSeconds;
            o.SelfFenceAfterSeconds = o.LeaseSeconds - (3 * heartbeatSeconds);
        };
        setup.Services = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IInstanceState>(state));
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        };
    });

    [Theory]
    [Trait("Req", "HST-022")]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Startup_MissingOrOlderSchema_FailsAskingToMigrate(int? version)
    {
        await using var harness = new HostingHarness();
        harness.Provider.OnGetSchemaVersion = () => version;

        var exception = await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);

        Assert.Contains("migrate", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, harness.Log.Count(Calls.Register));
        Assert.Equal(0, harness.Log.Count(Calls.StartupChecks));
        Assert.Equal(0, harness.Log.Count(Calls.ApplySchema));
        Assert.Equal(HealthStatus.Unhealthy, await CheckAsync(harness, "startup"));
    }

    [Theory]
    [Trait("Req", "HST-022")]
    [Trait("Req", "HST-024")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Startup_ExpectedOrNewerSchema_PassesOnceRegistered(int version)
    {
        await using var harness = new HostingHarness();
        harness.Provider.OnGetSchemaVersion = () => version;

        await harness.StartAsync();

        await HostingHarness.UntilAsync(
            () => harness.Services.GetRequiredService<IInstanceState>().IsActive, "the registration");
        Assert.Equal(HealthStatus.Healthy, await CheckAsync(harness, "startup"));
    }

    [Theory]
    [Trait("Req", "HST-022")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_SchemaQueryOrProviderCheckThrows_FailsWithoutRetry(bool schema)
    {
        await using var harness = new HostingHarness();
        if (schema)
        {
            harness.Provider.OnGetSchemaVersion = () => throw new FakeDbException();
        }
        else
        {
            harness.Provider.OnStartupChecks = () => throw new FakeDbException();
        }

        await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);

        Assert.Equal(1, harness.Log.Count(Calls.SchemaVersion));
        Assert.Equal(schema ? 0 : 1, harness.Log.Count(Calls.StartupChecks));
        Assert.Equal(0, harness.Log.Count(Calls.Register));
    }

    [Fact]
    [Trait("Req", "HST-022")]
    [Trait("Req", "HST-024")]
    public async Task StartupHealth_InstanceRowNotYetInserted_IsUnhealthyUntilItIs()
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.HeartbeatIntervalSeconds = 1);
        var fail = true;
        harness.Control.OnRegister = _ =>
        {
            if (Volatile.Read(ref fail))
            {
                throw new FakeDbException();
            }
        };
        await harness.StartAsync();
        await HostingHarness.UntilAsync(() => harness.Log.Count(Calls.Register) > 0, "an attempt to register");

        var before = await CheckAsync(harness, "startup");
        Volatile.Write(ref fail, false);
        await HostingHarness.UntilAsync(
            () => harness.Services.GetRequiredService<IInstanceState>().IsActive, "the registration");
        var after = await CheckAsync(harness, "startup");

        Assert.Equal(HealthStatus.Unhealthy, before);
        Assert.Equal(HealthStatus.Healthy, after);
    }

    [Fact]
    [Trait("Req", "HST-023")]
    [Trait("Req", "HST-022")]
    public async Task Startup_ProviderChecks_RunAfterTheSchemaAndBeforeRegistration()
    {
        await using var harness = new HostingHarness();

        await harness.StartAsync();
        await HostingHarness.UntilAsync(() => harness.Log.Count(Calls.Register) > 0, "the registration");

        var schema = Assert.Single(harness.Log.Of(Calls.SchemaVersion));
        var checks = Assert.Single(harness.Log.Of(Calls.StartupChecks));
        Assert.True(schema.Sequence < checks.Sequence);
        Assert.True(checks.Sequence < harness.Log.Of(Calls.Register)[0].Sequence);
    }

    [Fact]
    [Trait("Req", "HST-023")]
    public async Task Startup_ErrorFindings_StopStartupWithEveryMessage()
    {
        await using var harness = new HostingHarness();
        harness.Provider.OnStartupChecks = () =>
        [
            new StartupCheckFinding(StartupCheckSeverity.Error, "first-problem"),
            new StartupCheckFinding(StartupCheckSeverity.Warning, "only-a-warning"),
            new StartupCheckFinding(StartupCheckSeverity.Error, "second-problem"),
        ];

        var exception = await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);

        Assert.Contains("first-problem", exception.Message, StringComparison.Ordinal);
        Assert.Contains("second-problem", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, harness.Log.Count(Calls.Register));
    }

    [Fact]
    [Trait("Req", "HST-023")]
    public async Task Startup_WarningFinding_IsLoggedAndStartupGoesOn()
    {
        await using var harness = new HostingHarness();
        harness.Provider.OnStartupChecks =
            () => [new StartupCheckFinding(StartupCheckSeverity.Warning, "only-a-warning")];

        await harness.StartAsync();

        Assert.Contains(
            harness.Logs.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("only-a-warning", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "HST-024")]
    public async Task HealthChecks_Registered_AreThreeWithOneTagEach()
    {
        await using var harness = new HostingHarness();

        var checks = harness.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value
            .Registrations
            .Select(r => (r.Name, Tags: string.Join(",", r.Tags)))
            .Order()
            .ToList();

        Assert.Equal(
            [("mcptasks-live", "live"), ("mcptasks-ready", "ready"), ("mcptasks-startup", "startup")],
            checks);
    }

    [Fact]
    [Trait("Req", "HST-024")]
    public async Task StartupHealth_BeforeStart_IsUnhealthy()
    {
        await using var harness = new HostingHarness();

        Assert.Equal(HealthStatus.Unhealthy, await CheckAsync(harness, "startup"));
    }

    [Fact]
    [Trait("Req", "HST-024")]
    public async Task StartupHealth_AfterTheInstanceStopsBeingActive_StaysHealthy()
    {
        await using var harness = new HostingHarness();
        await harness.StartAsync();
        var state = harness.Services.GetRequiredService<IInstanceState>();
        await HostingHarness.UntilAsync(() => state.IsActive, "the registration");
        Assert.Equal(HealthStatus.Healthy, await CheckAsync(harness, "startup"));

        harness.Services.GetRequiredService<IDrainControl>().BeginDrain();
        await HostingHarness.UntilAsync(() => !state.IsActive, "the drain");

        Assert.Equal(HealthStatus.Healthy, await CheckAsync(harness, "startup"));
    }

    [Theory]
    [Trait("Req", "HST-020")]
    [InlineData(5, null, false)]
    [InlineData(5, 0.0, true)]
    [InlineData(5, 15.0, true)]
    [InlineData(5, 15.001, false)]
    [InlineData(10, 30.0, true)]
    [InlineData(10, 30.001, false)]
    public async Task Live_HeartbeatThreadTick_MustBeRecent(int heartbeat, double? age, bool healthy)
    {
        var time = new FakeTimeProvider();
        var state = new ControlledState();
        await using var harness = WithState(state, time, heartbeat);
        state.HeartbeatThreadLastTick = age is null ? null : time.GetTimestamp();
        time.Advance(TimeSpan.FromSeconds(age ?? 0));

        var status = await CheckAsync(harness, "live");

        Assert.Equal(healthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, status);
        Assert.Equal(0, harness.Log.Count(Calls.OpenConnection));
        Assert.Equal(0, harness.Log.Count(Calls.SchemaVersion));
    }

    [Fact]
    [Trait("Req", "HST-020")]
    public async Task Live_DatabaseUnreachableAndDraining_IsStillHealthy()
    {
        var time = new FakeTimeProvider();
        var state = new ControlledState { IsActive = false, IsFenced = true, IsDraining = true };
        await using var harness = WithState(state, time);
        state.HeartbeatThreadLastTick = time.GetTimestamp();
        // The monotonic clock decides: the wall clock may jump.
        time.JumpWallClock(TimeSpan.FromHours(1));

        Assert.Equal(HealthStatus.Healthy, await CheckAsync(harness, "live"));
    }

    [Theory]
    [Trait("Req", "HST-021")]
    [InlineData("healthy", true)]
    [InlineData("at-the-limit", true)]
    [InlineData("never-reached", false)]
    [InlineData("reached-too-long-ago", false)]
    [InlineData("inactive", false)]
    [InlineData("fenced", false)]
    [InlineData("draining", false)]
    public async Task Ready_State_IsHealthyOnlyWhenReachableActiveAndNotFencedOrDraining(
        string situation, bool healthy)
    {
        var time = new FakeTimeProvider();
        var state = new ControlledState { IsActive = true };
        await using var harness = WithState(state, time);
        state.HeartbeatThreadLastTick = time.GetTimestamp();
        state.DatabaseLastReachable = situation == "never-reached" ? null : time.GetTimestamp();
        switch (situation)
        {
            case "at-the-limit":
                time.Advance(TimeSpan.FromSeconds(15));
                break;
            case "reached-too-long-ago":
                time.Advance(TimeSpan.FromSeconds(15.001));
                break;
            case "inactive":
                state.IsActive = false;
                break;
            case "fenced":
                state.IsFenced = true;
                break;
            case "draining":
                state.IsDraining = true;
                break;
        }

        var status = await CheckAsync(harness, "ready");

        Assert.Equal(healthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, status);
        Assert.Equal(0, harness.Log.Count(Calls.OpenConnection));
        Assert.Equal(0, harness.Log.Count(Calls.SchemaVersion));
    }

    private sealed class ControlledState : IInstanceState
    {
        public Guid InstanceId { get; } = Guid.NewGuid();

        public bool IsActive { get; set; }

        public bool IsFenced { get; set; }

        public bool IsDraining { get; set; }

        public bool IsLeader => false;

        public long? LastHeartbeatStart => DatabaseLastReachable;

        public long? HeartbeatThreadLastTick { get; set; }

        public long? DatabaseLastReachable { get; set; }

        public long? SelfFenceDeadline => null;

        public CancellationToken FenceToken => CancellationToken.None;
    }
}
