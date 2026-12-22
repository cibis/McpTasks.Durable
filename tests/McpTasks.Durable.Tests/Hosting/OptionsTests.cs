using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Tests.Hosting;

public sealed class OptionsTests
{
    private static readonly (string Name, object Value)[] _defaults =
    [
        ("HeartbeatIntervalSeconds", 5),
        ("LeaseSeconds", 90),
        ("SelfFenceAfterSeconds", 75),
        ("ReaperInterval", TimeSpan.FromSeconds(5)),
        ("ReaperHeartbeatWindow", TimeSpan.FromSeconds(10)),
        ("ReaperReconnectGrace", TimeSpan.FromSeconds(10)),
        ("InstanceLoopInterval", TimeSpan.FromMilliseconds(500)),
        ("IdleClaimInterval", TimeSpan.FromSeconds(1)),
        ("ClaimBatchSize", 16),
        ("MaxConcurrentTasks", 50),
        ("MaxWaitingTasks", 200),
        ("AdmissionStatisticsInterval", TimeSpan.FromSeconds(5)),
        ("AdmissionMaxWait", TimeSpan.FromMinutes(30)),
        ("AdmissionMinClaims", 10),
        ("MaxQueuedPerOwner", 100),
        ("MaxQueuedTasks", 10_000),
        ("QueuedPollIntervalMin", TimeSpan.FromSeconds(5)),
        ("QueuedPollIntervalMax", TimeSpan.FromSeconds(30)),
        ("ShortRunPollInterval", TimeSpan.FromSeconds(1)),
        ("MediumRunPollInterval", TimeSpan.FromSeconds(2)),
        ("LongRunPollInterval", TimeSpan.FromSeconds(5)),
        ("WaitingPollInterval", TimeSpan.FromSeconds(5)),
        ("GetRateLimitPerSecond", 5),
        ("GetRateLimitBurst", 20),
        ("WriteRateLimitPerSecond", 5),
        ("WriteRateLimitBurst", 20),
        ("MaxArgumentsBytes", 1024 * 1024),
        ("MaxAnswerBytes", 256 * 1024),
        ("StatusMessageInterval", TimeSpan.FromSeconds(15)),
        ("MaxInputWait", TimeSpan.FromMinutes(60)),
        ("ControlStatementTimeout", TimeSpan.FromSeconds(2)),
        ("DataStatementTimeout", TimeSpan.FromSeconds(5)),
        ("MainPoolMax", 20),
        ("PoolWaitShedThreshold", TimeSpan.FromSeconds(2)),
        ("FinalMoveRetryInitialDelay", TimeSpan.FromMilliseconds(500)),
        ("FinalMoveRetryMaxDelay", TimeSpan.FromSeconds(5)),
        ("TerminationGracePeriodSeconds", 30),
        ("DrainSafetyMargin", TimeSpan.FromSeconds(15)),
        ("PreStopDelaySeconds", 15),
        ("CleanerInterval", TimeSpan.FromSeconds(60)),
        ("CleanerBatchSize", 1_000),
        ("CleanerTimeBudget", TimeSpan.FromSeconds(30)),
        ("MaxResultBytes", 1024 * 1024),
        ("TaskTtl", TimeSpan.FromHours(24)),
        ("FinishedRetention", TimeSpan.FromHours(24)),
    ];

    /// <summary>A value for each option that differs from its default and is valid with the others.</summary>
    private static readonly (string Name, string Text, object Value)[] _configured =
    [
        ("HeartbeatIntervalSeconds", "4", 4),
        ("LeaseSeconds", "120", 120),
        ("SelfFenceAfterSeconds", "60", 60),
        ("ReaperInterval", "00:00:06", TimeSpan.FromSeconds(6)),
        ("ReaperHeartbeatWindow", "00:00:11", TimeSpan.FromSeconds(11)),
        ("ReaperReconnectGrace", "00:00:12", TimeSpan.FromSeconds(12)),
        ("InstanceLoopInterval", "00:00:00.700", TimeSpan.FromMilliseconds(700)),
        ("IdleClaimInterval", "00:00:02", TimeSpan.FromSeconds(2)),
        ("ClaimBatchSize", "8", 8),
        ("MaxConcurrentTasks", "7", 7),
        ("MaxWaitingTasks", "9", 9),
        ("AdmissionStatisticsInterval", "00:00:07", TimeSpan.FromSeconds(7)),
        ("AdmissionMaxWait", "00:03:00", TimeSpan.FromMinutes(3)),
        ("AdmissionMinClaims", "3", 3),
        ("MaxQueuedPerOwner", "11", 11),
        ("MaxQueuedTasks", "12", 12),
        ("QueuedPollIntervalMin", "00:00:06", TimeSpan.FromSeconds(6)),
        ("QueuedPollIntervalMax", "00:00:40", TimeSpan.FromSeconds(40)),
        ("ShortRunPollInterval", "00:00:02", TimeSpan.FromSeconds(2)),
        ("MediumRunPollInterval", "00:00:03", TimeSpan.FromSeconds(3)),
        ("LongRunPollInterval", "00:00:06", TimeSpan.FromSeconds(6)),
        ("WaitingPollInterval", "00:00:07", TimeSpan.FromSeconds(7)),
        ("GetRateLimitPerSecond", "6", 6),
        ("GetRateLimitBurst", "21", 21),
        ("WriteRateLimitPerSecond", "7", 7),
        ("WriteRateLimitBurst", "22", 22),
        ("MaxArgumentsBytes", "4096", 4096),
        ("MaxAnswerBytes", "2048", 2048),
        ("StatusMessageInterval", "00:00:16", TimeSpan.FromSeconds(16)),
        ("MaxInputWait", "00:30:00", TimeSpan.FromMinutes(30)),
        ("ControlStatementTimeout", "00:00:03", TimeSpan.FromSeconds(3)),
        ("DataStatementTimeout", "00:00:06", TimeSpan.FromSeconds(6)),
        ("MainPoolMax", "21", 21),
        ("PoolWaitShedThreshold", "00:00:03", TimeSpan.FromSeconds(3)),
        ("FinalMoveRetryInitialDelay", "00:00:00.600", TimeSpan.FromMilliseconds(600)),
        ("FinalMoveRetryMaxDelay", "00:00:06", TimeSpan.FromSeconds(6)),
        ("TerminationGracePeriodSeconds", "55", 55),
        ("DrainSafetyMargin", "00:00:16", TimeSpan.FromSeconds(16)),
        ("PreStopDelaySeconds", "3", 3),
        ("PreStopEndpoint", "configured-endpoint", "configured-endpoint"),
        ("CleanerInterval", "00:01:10", TimeSpan.FromSeconds(70)),
        ("CleanerBatchSize", "500", 500),
        ("CleanerTimeBudget", "00:00:20", TimeSpan.FromSeconds(20)),
        ("MaxResultBytes", "2048", 2048),
        ("TaskTtl", "12:00:00", TimeSpan.FromHours(12)),
        ("FinishedRetention", "13:00:00", TimeSpan.FromHours(13)),
    ];

    private static object? Read(DurableTasksOptions options, string name) =>
        typeof(DurableTasksOptions).GetProperty(name)!.GetValue(options);

    [Fact]
    [Trait("Req", "HST-010")]
    [Trait("Req", "HST-016")]
    [Trait("Req", "HST-051")]
    [Trait("Req", "HST-052")]
    public async Task Options_NothingSet_HaveTheDocumentedDefaults()
    {
        await using var harness = new HostingHarness(setup => setup.QuickStop = false);

        var options = harness.Options;

        Assert.All(_defaults, d => Assert.Equal((d.Name, d.Value), (d.Name, Read(options, d.Name))));
        Assert.Null(options.PreStopEndpoint);
        Assert.Empty(options.InstanceLabels);
        Assert.Empty(options.AllowedOrigins);
    }

    [Fact]
    [Trait("Req", "HST-010")]
    [Trait("Req", "HST-016")]
    [Trait("Req", "HST-051")]
    [Trait("Req", "HST-052")]
    public async Task Options_TasksSection_BindsEveryOption()
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.QuickStop = false;
            foreach (var (name, text, _) in _configured)
            {
                setup.Configuration[$"Tasks:{name}"] = text;
            }

            setup.Configuration["Tasks:InstanceLabels:region"] = "north";
        });

        var options = harness.Options;

        Assert.All(_configured, c => Assert.Equal((c.Name, c.Value), (c.Name, Read(options, c.Name))));
        Assert.Equal("north", options.InstanceLabels["region"]);
    }

    [Fact]
    [Trait("Req", "HST-010")]
    public void Options_EveryPublicSetting_IsCoveredByTheseTests()
    {
        var settings = typeof(DurableTasksOptions).GetProperties()
            .Where(p => p.CanWrite && p.SetMethod!.IsPublic)
            .Select(p => p.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(_configured.Select(c => c.Name).Order(StringComparer.Ordinal), settings);
    }

    [Fact]
    [Trait("Req", "HST-010")]
    public async Task Options_DelegateAndConfiguration_TheDelegateWins()
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.Configuration["Tasks:LeaseSeconds"] = "120";
            setup.Configuration["Tasks:MaxQueuedTasks"] = "50";
            setup.Options = o => o.LeaseSeconds = 150;
        });

        Assert.Equal(150, harness.Options.LeaseSeconds);
        Assert.Equal(50, harness.Options.MaxQueuedTasks);
    }

    [Theory]
    [Trait("Req", "HST-011")]
    [InlineData(5, 90, 75, true)]
    [InlineData(5, 90, 76, false)]
    [InlineData(5, 30, 15, true)]
    [InlineData(5, 30, 16, false)]
    [InlineData(5, 29, 10, false)]
    [InlineData(10, 90, 60, true)]
    [InlineData(10, 90, 61, false)]
    [InlineData(16, 90, 30, false)]
    public async Task Startup_TimerRatios_AreChecked(int heartbeat, int lease, int fence, bool valid)
    {
        await using var harness = new HostingHarness(setup => setup.Options = o =>
        {
            o.HeartbeatIntervalSeconds = heartbeat;
            o.LeaseSeconds = lease;
            o.SelfFenceAfterSeconds = fence;
        });

        if (valid)
        {
            await harness.StartAsync();
        }
        else
        {
            await Assert.ThrowsAsync<OptionsValidationException>(harness.StartAsync);
            Assert.Equal(0, harness.Log.Count(Calls.Register));
        }
    }

    [Theory]
    [Trait("Req", "HST-051")]
    [InlineData("WriteRateLimitPerSecond", 0, false)]
    [InlineData("WriteRateLimitPerSecond", -1, false)]
    [InlineData("WriteRateLimitPerSecond", 1, true)]
    [InlineData("WriteRateLimitBurst", 0, false)]
    [InlineData("WriteRateLimitBurst", -1, false)]
    [InlineData("WriteRateLimitBurst", 1, true)]
    [InlineData("MaxArgumentsBytes", 1023, false)]
    [InlineData("MaxArgumentsBytes", 1024, true)]
    [InlineData("MaxArgumentsBytes", 16 * 1024 * 1024, true)]
    [InlineData("MaxArgumentsBytes", 16 * 1024 * 1024 + 1, false)]
    [InlineData("MaxAnswerBytes", 1023, false)]
    [InlineData("MaxAnswerBytes", 1024, true)]
    [InlineData("MaxAnswerBytes", 16 * 1024 * 1024, true)]
    [InlineData("MaxAnswerBytes", 16 * 1024 * 1024 + 1, false)]
    [InlineData("MaxArgumentsBytes", 0, false)]
    [InlineData("MaxAnswerBytes", 0, false)]
    public async Task Startup_WriteRateAndSizeOptions_AreRangeChecked(string name, int value, bool valid)
    {
        await using var harness = new HostingHarness(setup => setup.Options = o =>
            typeof(DurableTasksOptions).GetProperty(name)!.SetValue(o, value));

        if (valid)
        {
            await harness.StartAsync();
        }
        else
        {
            var exception = await Assert.ThrowsAsync<OptionsValidationException>(harness.StartAsync);
            Assert.Contains(name, exception.Message, StringComparison.Ordinal);
            Assert.Equal(0, harness.Log.Count(Calls.Register));
        }
    }

    [Theory]
    [Trait("Req", "HST-052")]
    [InlineData("MaxArgumentsBytes", 1023, false)]
    [InlineData("MaxArgumentsBytes", 1024, true)]
    [InlineData("MaxAnswerBytes", 16 * 1024 * 1024 + 1, false)]
    [InlineData("MaxAnswerBytes", 16 * 1024 * 1024, true)]
    public async Task Startup_SizeOptionsFromConfiguration_AreRangeChecked(string name, int value, bool valid)
    {
        await using var harness = new HostingHarness(setup =>
            setup.Configuration[$"Tasks:{name}"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (valid)
        {
            await harness.StartAsync();
        }
        else
        {
            var exception = await Assert.ThrowsAsync<OptionsValidationException>(harness.StartAsync);
            Assert.Contains(name, exception.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [Trait("Req", "HST-012")]
    [InlineData(24 * 3600, 24 * 3600, true)]
    [InlineData(24 * 3600, 24 * 3600 - 1, false)]
    [InlineData(3600, 30 * 24 * 3600, true)]
    [InlineData(3600, 30 * 24 * 3600 + 1, false)]
    public async Task Startup_FinishedRetention_IsBetweenTheTtlAndThirtyDays(int ttl, int retention, bool valid)
    {
        await using var harness = new HostingHarness(setup => setup.Options = o =>
        {
            o.TaskTtl = TimeSpan.FromSeconds(ttl);
            o.FinishedRetention = TimeSpan.FromSeconds(retention);
        });

        if (valid)
        {
            await harness.StartAsync();
        }
        else
        {
            await Assert.ThrowsAsync<OptionsValidationException>(harness.StartAsync);
        }
    }

    [Fact]
    [Trait("Req", "HST-012")]
    public async Task Options_FinishedRetentionNotSet_IsTheTaskTtl()
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.TaskTtl = TimeSpan.FromHours(2));

        Assert.Equal(TimeSpan.FromHours(2), harness.Options.FinishedRetention);
    }

    [Theory]
    [Trait("Req", "HST-013")]
    [InlineData(24 * 60, 30)]
    [InlineData(60, 30)]
    [InlineData(40, 20)]
    [InlineData(5, 2.5)]
    public async Task Options_AdmissionMaxWaitNotSet_IsHalfTheTtlCappedAtThirtyMinutes(
        int ttlMinutes, double expectedMinutes)
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.TaskTtl = TimeSpan.FromMinutes(ttlMinutes));

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), harness.Options.AdmissionMaxWait);
    }

    [Fact]
    [Trait("Req", "HST-013")]
    public async Task Options_AdmissionMaxWaitSet_IsKept()
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.AdmissionMaxWait = TimeSpan.FromHours(2));

        Assert.Equal(TimeSpan.FromHours(2), harness.Options.AdmissionMaxWait);
    }

    [Theory]
    [Trait("Req", "HST-014")]
    [InlineData("Production", false)]
    [InlineData("Production", true)]
    [InlineData("Staging", false)]
    public async Task Startup_OutsideDevelopmentWithoutAKeyRepository_Fails(string environment, bool ephemeral)
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.Environment = environment;
            setup.EphemeralKeys = ephemeral;
        });

        var exception = await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);

        Assert.Contains("key ring", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("application name", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, harness.Log.Count(Calls.Register));
    }

    [Fact]
    [Trait("Req", "HST-014")]
    public async Task Startup_OutsideDevelopmentWithAKeyRepository_Succeeds()
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.Environment = Environments.Production;
            setup.EphemeralKeys = false;
            setup.Services = services => services.Configure<KeyManagementOptions>(
                o => o.XmlRepository = new MemoryRepository());
        });

        await harness.StartAsync();
    }

    [Fact]
    [Trait("Req", "HST-014")]
    public async Task Startup_InDevelopmentWithTheDefaultKeyStore_Succeeds()
    {
        await using var harness = new HostingHarness(setup => setup.EphemeralKeys = false);

        await harness.StartAsync();
    }

    [Fact]
    [Trait("Req", "HST-014")]
    [Trait("Req", "HST-040")]
    public async Task Startup_OutsideDevelopmentWithoutAProtector_RunsNoKeyRingCheck()
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.Environment = Environments.Production;
            setup.UseDataProtection = false;
            setup.AddDataProtection = false;
        });

        await harness.StartAsync();
    }

    [Fact]
    [Trait("Req", "HST-014")]
    public async Task Startup_OutsideDevelopmentWithARegisteredProtector_RunsNoKeyRingCheck()
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.Environment = Environments.Production;
            setup.UseDataProtection = true;
            setup.EphemeralKeys = true;
            setup.Services = services => services.AddSingleton<IMcpTaskRequestProtector>(new RecordingRequestProtector());
        });

        await harness.StartAsync();
    }

    [Theory]
    [Trait("Req", "HST-015")]
    [InlineData(59, true)]
    [InlineData(60, false)]
    [InlineData(90, false)]
    public async Task Startup_ShortShutdownTimeout_WarnsAndLeavesItUnchanged(int timeout, bool warns)
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.Options = o => o.TerminationGracePeriodSeconds = 60;
            setup.Services = services => services.Configure<HostOptions>(
                o => o.ShutdownTimeout = TimeSpan.FromSeconds(timeout));
        });

        await harness.StartAsync();

        Assert.Equal(
            warns,
            harness.Logs.Entries.Any(e => e.Level == LogLevel.Warning
                && e.Message.Contains("shutdown", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(
            TimeSpan.FromSeconds(timeout),
            harness.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }

    [Theory]
    [Trait("Req", "HST-016")]
    [InlineData(60, 15, 45)]
    [InlineData(40, 5, 35)]
    [InlineData(15, 15, 0)]
    [InlineData(5, 15, 0)]
    public async Task Drain_Window_IsTheGracePeriodLessTheMargin(int grace, int margin, int window)
    {
        var time = new FakeTimeProvider();
        await using var harness = new HostingHarness(setup =>
        {
            setup.Options = o =>
            {
                o.TerminationGracePeriodSeconds = grace;
                o.DrainSafetyMargin = TimeSpan.FromSeconds(margin);
            };
            setup.Services = services => Microsoft.Extensions.DependencyInjection.Extensions
                .ServiceCollectionDescriptorExtensions
                .Replace(services, ServiceDescriptor.Singleton<TimeProvider>(time));
        });
        await harness.StartAsync();
        var drain = harness.Services.GetRequiredService<IDrainControl>();
        var started = time.GetTimestamp();

        drain.BeginDrain();

        await HostingHarness.UntilAsync(() => drain.DrainDeadline is not null, "the drain deadline");
        Assert.Equal(TimeSpan.FromSeconds(window), time.GetElapsedTime(started, drain.DrainDeadline!.Value));
    }

    private sealed class MemoryRepository : IXmlRepository
    {
        private readonly List<System.Xml.Linq.XElement> _elements = [];

        public IReadOnlyCollection<System.Xml.Linq.XElement> GetAllElements()
        {
            lock (_elements)
            {
                return [.. _elements];
            }
        }

        public void StoreElement(System.Xml.Linq.XElement element, string friendlyName)
        {
            lock (_elements)
            {
                _elements.Add(element);
            }
        }
    }
}
