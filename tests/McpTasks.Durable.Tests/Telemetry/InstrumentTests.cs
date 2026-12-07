using System.Diagnostics.Metrics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Telemetry;

/// <summary>The instruments of architecture §12, written out as the spec names them.</summary>
public sealed class InstrumentTests
{
    private static readonly Guid _instance = Guid.NewGuid();

    /// <summary>Name, kind, attribute keys and whether the value is a duration.</summary>
    private static readonly (string Name, Type Kind, string[] Attributes, bool Duration)[] _instruments =
    [
        ("mcptasks.tasks.active", typeof(ObservableGauge<>), ["instance", "state"], false),
        ("mcptasks.queue.depth", typeof(ObservableGauge<>), [], false),
        ("mcptasks.queue.oldest_age", typeof(ObservableGauge<>), [], true),
        ("mcptasks.queue.wait", typeof(Histogram<>), [], true),
        ("mcptasks.admission.estimated_wait", typeof(ObservableGauge<>), [], true),
        ("mcptasks.calls.rejected", typeof(Counter<>), ["reason"], false),
        ("mcptasks.tasks.terminal", typeof(Counter<>), ["reason", "status"], false),
        ("mcptasks.instance.restarts", typeof(Counter<>), ["cause"], false),
        ("mcptasks.heartbeat.duration", typeof(Histogram<>), [], true),
        ("mcptasks.heartbeat.failures", typeof(Counter<>), [], false),
        ("mcptasks.heartbeat.lateness", typeof(Histogram<>), [], true),
        ("mcptasks.fence.events", typeof(Counter<>), ["reason"], false),
        ("mcptasks.reaper.instances_reaped", typeof(Counter<>), [], false),
        ("mcptasks.pool.wait", typeof(Histogram<>), ["pool"], true),
        ("mcptasks.loop.duration", typeof(Histogram<>), [], true),
        ("mcptasks.answers.waiting_for_slot", typeof(ObservableGauge<>), [], false),
        ("mcptasks.db.cleanup_debt", typeof(ObservableGauge<>), ["provider"], false),
        ("mcptasks.db.oldest_xact_age", typeof(ObservableGauge<>), ["provider"], true),
        ("mcptasks.cleaner.backlog", typeof(ObservableGauge<>), [], false),
        ("mcptasks.cache.hits", typeof(Counter<>), [], false),
        ("mcptasks.cache.misses", typeof(Counter<>), [], false),
    ];

    /// <summary>Records every counter and histogram once and supplies every gauge.</summary>
    private static IReadOnlyList<Measurement> UseEverything(TelemetryHarness telemetry)
    {
        var metrics = telemetry.Metrics;
        metrics.QueueWait(TimeSpan.FromSeconds(2));
        metrics.CallRejected(CallRejectionReason.Shed);
        metrics.TaskTerminal(TaskTerminalStatus.Failed, TaskTerminalReason.Ttl);
        metrics.InstanceRestarted(McpTasksTelemetry.RestartCauses.Drain);
        metrics.HeartbeatCompleted(TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(250));
        metrics.HeartbeatFailed();
        metrics.FenceEvent(FenceReason.Watchdog);
        metrics.InstancesReaped(4);
        metrics.PoolWait(McpTasksPool.Main, TimeSpan.FromMilliseconds(500));
        metrics.LoopCompleted(TimeSpan.FromMilliseconds(125));
        metrics.CacheHit();
        metrics.CacheMiss();
        metrics.ObserveActiveTasks(() => new ActiveTaskCounts(_instance, 3, 2));
        metrics.ObserveQueue(() => new QueueStatistics(7, TimeSpan.FromSeconds(90), 0, 0, DateTimeOffset.UnixEpoch));
        metrics.ObserveEstimatedWait(() => TimeSpan.FromMilliseconds(2500));
        metrics.ObserveAnswersWaitingForSlot(() => 6);
        metrics.ObserveStorageDiagnostics("fake", () => new StorageDiagnostics(123, TimeSpan.FromSeconds(30)));
        metrics.ObserveCleanerBacklog(() => 500_000);
        var collected = telemetry.Recorder.Collect();
        return [.. telemetry.Recorder.Recorded.Where(m => !collected.Contains(m)), .. collected];
    }

    private static double Value(IEnumerable<Measurement> measurements, string name) =>
        Assert.Single(measurements, m => m.Name == name).Value;

    [Fact]
    [Trait("Req", "TEL-001")]
    public void Instruments_AllOfThem_AreCreatedFromOneMeterNamedMcpTasks()
    {
        using var telemetry = new TelemetryHarness();

        UseEverything(telemetry);

        var meter = Assert.Single(telemetry.Recorder.Instruments.Select(i => i.Meter).Distinct());
        Assert.Equal("McpTasks", meter.Name);
        Assert.Same(telemetry.Metrics, telemetry.Services.GetRequiredService<IMcpTasksMetrics>());
    }

    [Fact]
    [Trait("Req", "TEL-001")]
    public void Traces_ActivitySource_IsOneAndNamedMcpTasks()
    {
        using var telemetry = new TelemetryHarness();

        var source = telemetry.Tracing.ActivitySource;

        Assert.Equal("McpTasks", source.Name);
        Assert.Same(source, telemetry.Services.GetRequiredService<IMcpTasksTracing>().ActivitySource);
    }

    [Fact]
    [Trait("Req", "TEL-002")]
    public void Instruments_NamesAndTypes_AreExactlyTheListedOnes()
    {
        using var telemetry = new TelemetryHarness();

        UseEverything(telemetry);

        Assert.Equal(
            _instruments.Select(i => $"{i.Name} {i.Kind.Name}").Order(StringComparer.Ordinal),
            telemetry.Recorder.Instruments
                .Select(i => $"{i.Name} {i.GetType().GetGenericTypeDefinition().Name}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "TEL-002")]
    public void Measurements_Attributes_AreExactlyTheListedOnes()
    {
        using var telemetry = new TelemetryHarness();

        var measurements = UseEverything(telemetry);

        Assert.All(_instruments, expected =>
        {
            var found = measurements.Where(m => m.Name == expected.Name).ToList();
            Assert.True(found.Count > 0, $"{expected.Name} reported nothing.");
            Assert.All(
                found,
                m => Assert.Equal(
                    $"{expected.Name}: {string.Join(',', expected.Attributes)}",
                    $"{expected.Name}: {string.Join(',', m.Tags.Keys.Order(StringComparer.Ordinal))}"));
        });
    }

    [Fact]
    [Trait("Req", "TEL-002")]
    public void Instruments_Durations_UseTheUnitSeconds()
    {
        using var telemetry = new TelemetryHarness();

        UseEverything(telemetry);

        Assert.All(
            _instruments.Where(i => i.Duration),
            expected => Assert.Equal(
                $"{expected.Name}: s",
                $"{expected.Name}: {telemetry.Recorder.Instruments.Single(i => i.Name == expected.Name).Unit}"));
    }

    [Fact]
    [Trait("Req", "TEL-002")]
    public void CountersAndHistograms_Recording_ReportsTheValuesWithDurationsInSeconds()
    {
        using var telemetry = new TelemetryHarness();

        var measurements = UseEverything(telemetry);

        Assert.Equal(2, Value(measurements, "mcptasks.queue.wait"));
        Assert.Equal(1.5, Value(measurements, "mcptasks.heartbeat.duration"));
        Assert.Equal(0.25, Value(measurements, "mcptasks.heartbeat.lateness"));
        Assert.Equal(0.5, Value(measurements, "mcptasks.pool.wait"));
        Assert.Equal(0.125, Value(measurements, "mcptasks.loop.duration"));
        Assert.Equal(4, Value(measurements, "mcptasks.reaper.instances_reaped"));
        Assert.All(
            [
                "mcptasks.calls.rejected", "mcptasks.tasks.terminal", "mcptasks.instance.restarts",
                "mcptasks.heartbeat.failures", "mcptasks.fence.events", "mcptasks.cache.hits",
                "mcptasks.cache.misses",
            ],
            name => Assert.Equal(1, Value(measurements, name)));
    }

    [Fact]
    [Trait("Req", "TEL-002")]
    public void Gauges_WithSources_ReportTheirNumbers()
    {
        using var telemetry = new TelemetryHarness();
        UseEverything(telemetry);

        var measurements = telemetry.Recorder.Collect();

        var active = measurements.Where(m => m.Name == "mcptasks.tasks.active").ToList();
        Assert.Equal(
            [("running", 3d), ("waiting", 2d)],
            active.Select(m => (m.Tags["state"]!, m.Value)).Order());
        Assert.All(active, m => Assert.Equal(_instance, Guid.Parse(m.Tags["instance"]!)));
        Assert.Equal(7, Value(measurements, "mcptasks.queue.depth"));
        Assert.Equal(90, Value(measurements, "mcptasks.queue.oldest_age"));
        Assert.Equal(2.5, Value(measurements, "mcptasks.admission.estimated_wait"));
        Assert.Equal(6, Value(measurements, "mcptasks.answers.waiting_for_slot"));
        Assert.Equal(123, Value(measurements, "mcptasks.db.cleanup_debt"));
        Assert.Equal(30, Value(measurements, "mcptasks.db.oldest_xact_age"));
        Assert.Equal(500_000, Value(measurements, "mcptasks.cleaner.backlog"));
    }

    [Fact]
    [Trait("Req", "TEL-002")]
    public void Gauges_EmptyQueueAndNoOpenTransaction_ReportAgeZero()
    {
        using var telemetry = new TelemetryHarness();
        telemetry.Metrics.ObserveQueue(() => new QueueStatistics(0, null, 0, 0, DateTimeOffset.UnixEpoch));
        telemetry.Metrics.ObserveStorageDiagnostics("fake", () => new StorageDiagnostics(0, null));

        var measurements = telemetry.Recorder.Collect();

        Assert.Equal(0, Value(measurements, "mcptasks.queue.oldest_age"));
        Assert.Equal(0, Value(measurements, "mcptasks.db.oldest_xact_age"));
    }

    [Fact]
    [Trait("Req", "TEL-002")]
    public void Gauges_WithoutASourceOrWithANullOne_ReportNothing()
    {
        using var telemetry = new TelemetryHarness();
        Assert.Empty(telemetry.Recorder.Collect());

        telemetry.Metrics.ObserveActiveTasks(() => null);
        telemetry.Metrics.ObserveQueue(() => null);
        telemetry.Metrics.ObserveEstimatedWait(() => null);
        telemetry.Metrics.ObserveAnswersWaitingForSlot(() => null);
        telemetry.Metrics.ObserveStorageDiagnostics("fake", () => null);
        telemetry.Metrics.ObserveCleanerBacklog(() => null);

        Assert.Empty(telemetry.Recorder.Collect());
    }

    [Theory]
    [Trait("Req", "TEL-003")]
    [InlineData("OwnerQueueFull", "owner_queue_full")]
    [InlineData("QueueWait", "queue_wait")]
    [InlineData("QueueFull", "queue_full")]
    [InlineData("RateLimited", "rate_limited")]
    [InlineData("Shed", "shed")]
    [InlineData("Fenced", "fenced")]
    public void CallRejected_EachReason_CountsOnceWithThatReason(string reason, string attribute)
    {
        using var telemetry = new TelemetryHarness();

        telemetry.Metrics.CallRejected(Enum.Parse<CallRejectionReason>(reason));

        var counted = Assert.Single(telemetry.Recorder.Recorded);
        Assert.Equal("mcptasks.calls.rejected", counted.Name);
        Assert.Equal(1, counted.Value);
        Assert.Equal(attribute, counted.Tags["reason"]);
    }

    [Fact]
    [Trait("Req", "TEL-003")]
    public void CallRejectionReasons_AreTheSixListed() =>
        Assert.Equal(6, Enum.GetValues<CallRejectionReason>().Length);

    [Theory]
    [Trait("Req", "TEL-004")]
    [InlineData(TaskTerminalStatus.Failed, TaskTerminalReason.ToolError, "failed", "tool_error")]
    [InlineData(TaskTerminalStatus.Failed, TaskTerminalReason.InstanceDead, "failed", "instance_dead")]
    [InlineData(TaskTerminalStatus.Failed, TaskTerminalReason.Drained, "failed", "drained")]
    [InlineData(TaskTerminalStatus.Failed, TaskTerminalReason.Fenced, "failed", "fenced")]
    [InlineData(TaskTerminalStatus.Failed, TaskTerminalReason.Ttl, "failed", "ttl")]
    [InlineData(TaskTerminalStatus.Failed, TaskTerminalReason.InputTimeout, "failed", "input_timeout")]
    [InlineData(TaskTerminalStatus.Completed, TaskTerminalReason.None, "completed", "completed")]
    [InlineData(TaskTerminalStatus.Cancelled, TaskTerminalReason.None, "cancelled", "cancelled")]
    public void TaskTerminal_EachOutcome_CarriesStatusAndReason(
        TaskTerminalStatus status,
        TaskTerminalReason reason,
        string statusAttribute,
        string reasonAttribute)
    {
        using var telemetry = new TelemetryHarness();

        telemetry.Metrics.TaskTerminal(status, reason);

        var counted = Assert.Single(telemetry.Recorder.Recorded);
        Assert.Equal("mcptasks.tasks.terminal", counted.Name);
        Assert.Equal(1, counted.Value);
        Assert.Equal(statusAttribute, counted.Tags["status"]);
        Assert.Equal(reasonAttribute, counted.Tags["reason"]);
    }

    [Theory]
    [Trait("Req", "TEL-005")]
    [InlineData("Watchdog", "watchdog")]
    [InlineData("Reaped", "reaped")]
    public void FenceEvent_EachReason_CountsOnceWithThatReason(string reason, string attribute)
    {
        using var telemetry = new TelemetryHarness();

        telemetry.Metrics.FenceEvent(Enum.Parse<FenceReason>(reason));

        var counted = Assert.Single(telemetry.Recorder.Recorded);
        Assert.Equal("mcptasks.fence.events", counted.Name);
        Assert.Equal(attribute, counted.Tags["reason"]);
    }

    [Theory]
    [Trait("Req", "TEL-006")]
    [InlineData("Main", "main")]
    [InlineData("Control", "control")]
    public void PoolWait_EachPool_CarriesThatPool(string pool, string attribute)
    {
        using var telemetry = new TelemetryHarness();

        telemetry.Metrics.PoolWait(Enum.Parse<McpTasksPool>(pool), TimeSpan.FromSeconds(1));

        var recorded = Assert.Single(telemetry.Recorder.Recorded);
        Assert.Equal("mcptasks.pool.wait", recorded.Name);
        Assert.Equal(attribute, recorded.Tags["pool"]);
    }

    [Theory]
    [Trait("Req", "TEL-012")]
    [InlineData("drain")]
    [InlineData("fence")]
    public void InstanceRestarted_EachCause_CountsOnceWithThatCause(string cause)
    {
        using var telemetry = new TelemetryHarness();

        telemetry.Metrics.InstanceRestarted(cause);

        var counted = Assert.Single(telemetry.Recorder.Recorded);
        Assert.Equal("mcptasks.instance.restarts", counted.Name);
        Assert.Equal(1, counted.Value);
        Assert.Equal(cause, counted.Tags["cause"]);
    }

    [Fact]
    [Trait("Req", "TEL-012")]
    public void RestartCauses_TheConstants_AreDrainAndFence()
    {
        var causes = typeof(McpTasksTelemetry.RestartCauses)
            .GetFields()
            .Select(f => (string?)f.GetRawConstantValue());

        Assert.Equal(["drain", "fence"], causes.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "TEL-008")]
    public void InstanceLabels_Configured_AreAttributesOfTheMeterAndTheActivitySource()
    {
        using var telemetry = new TelemetryHarness(o =>
        {
            o.InstanceLabels["k8s.pod.name"] = "tasks-7f";
            o.InstanceLabels["Region"] = "eu-north";
        });
        string[] expected = ["Region=eu-north", "k8s.pod.name=tasks-7f"];

        UseEverything(telemetry);
        var source = telemetry.Tracing.ActivitySource;

        var meter = telemetry.Recorder.Instruments[0].Meter;
        Assert.Equal(expected, Text(meter.Tags));
        Assert.Equal(expected, Text(source.Tags));
    }

    [Fact]
    [Trait("Req", "TEL-008")]
    public void InstanceLabels_Configured_AreNotAttributesOfAnyMeasurement()
    {
        using var telemetry = new TelemetryHarness(o =>
        {
            o.InstanceLabels["k8s.pod.name"] = "tasks-7f";
            o.InstanceLabels["Region"] = "eu-north";
        });

        var measurements = UseEverything(telemetry);

        Assert.NotEmpty(measurements);
        Assert.All(
            measurements,
            m => Assert.Empty(m.Tags.Keys.Intersect(["k8s.pod.name", "Region"])));
    }

    [Fact]
    [Trait("Req", "TEL-008")]
    public void InstanceLabels_NoneConfigured_AddNoAttributes()
    {
        using var telemetry = new TelemetryHarness();

        UseEverything(telemetry);

        Assert.Empty(Text(telemetry.Recorder.Instruments[0].Meter.Tags));
        Assert.Empty(Text(telemetry.Tracing.ActivitySource.Tags));
    }

    private static IEnumerable<string> Text(IEnumerable<KeyValuePair<string, object?>>? tags) =>
        (tags ?? []).Select(t => $"{t.Key}={t.Value}").Order(StringComparer.Ordinal);
}
