// Compiled into both provider test projects.
using System.Diagnostics;
using System.Text.Json.Nodes;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.ControlPlane;
#else
namespace McpTasks.Durable.PostgreSql.Tests.ControlPlane;
#endif

/// <summary>Registration, heartbeat, fence and control statement limits of a running instance.</summary>
public sealed class HeartbeatTests(TestServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "CTL-010")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registration_AtStart_InsertsAnActiveRowWithItsLeaseAndLabels(bool labelled)
    {
        await using var db = await CreateAsync(server);
        await using var plane = new RunningControlPlane(db.Database.App, options =>
        {
            if (labelled)
            {
                options.InstanceLabels["pod"] = "pod-7";
                options.InstanceLabels["region"] = "north";
            }
        });
        // Absence can only be observed over a while.
        await Task.Delay(TimeSpan.FromSeconds(1), Token);
        Assert.Equal(0, await db.CountAsync("instances"));

        await plane.StartActiveAsync();

        Assert.Equal(
            [$"{plane.State.InstanceId}|active|"],
            await db.Admin.RowsAsync("SELECT instance_id, state, dead_reason FROM mcptasks.instances"));
        Assert.InRange(await db.SecondsFromNowAsync("instances", "lease_expires_at"), 25, 30);
        var labels = await db.Admin.ScalarAsync<string>("SELECT labels FROM mcptasks.instances");
        if (labelled)
        {
            var expected = new JsonObject { ["pod"] = "pod-7", ["region"] = "north" };
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(labels!)), labels);
        }
        else
        {
            Assert.Null(labels);
        }
    }

    [Fact]
    [Trait("Req", "CTL-010")]
    public async Task Registration_OfTwoInstances_UsesDifferentIds()
    {
        await using var db = await CreateAsync(server);
        await using var first = new RunningControlPlane(db.Database.App);
        await using var second = new RunningControlPlane(db.Database.App);

        await first.StartActiveAsync();
        await second.StartActiveAsync();

        Assert.NotEqual(first.State.InstanceId, second.State.InstanceId);
        Assert.Equal(2, await db.CountAsync("instances"));
    }

    [Fact]
    [Trait("Req", "CTL-010")]
    public async Task Registration_HeldUpByTheDatabase_DoesNotDelayStart()
    {
        await using var db = await CreateAsync(server);
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.ControlStatementTimeout = TimeSpan.FromSeconds(15));
        await using var holding = await db.BeginAsync();
        await holding.LockTableAsync("instances");
        var clock = Stopwatch.StartNew();

        await plane.StartAsync();

        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.False(plane.State.IsActive);
        await holding.RollbackAsync();
        await UntilAsync(() => plane.State.IsActive, "the registration");
    }

    [Fact]
    [Trait("Req", "CTL-010")]
    public async Task Registration_Refused_IsRetriedEveryHeartbeatIntervalUntilItSucceeds()
    {
        await using var db = await CreateAsync(server);
        await db.RefuseRegistrationsAsync();
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.HeartbeatIntervalSeconds = 2);

        await plane.StartAsync();

        var seen = new List<long>();
        var attempts = 0L;
        var clock = Stopwatch.StartNew();
        while (seen.Count < 4)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Only {attempts} attempts.");
            var now = await db.RegistrationAttemptsAsync();
            if (now > attempts)
            {
                attempts = now;
                seen.Add(Stopwatch.GetTimestamp());
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        }

        Assert.False(plane.State.IsActive);
        Assert.All(
            Gaps(seen),
            gap => Assert.InRange(gap, TimeSpan.FromSeconds(1.4), TimeSpan.FromSeconds(2.8)));
        await db.AllowRegistrationsAsync();
        await UntilAsync(() => plane.State.IsActive, "the registration");
        Assert.Equal(1, await db.CountAsync("instances"));
    }

    [Fact]
    [Trait("Req", "CTL-011")]
    public async Task Heartbeat_OfAnActiveInstance_ExtendsTheLeaseEveryInterval()
    {
        await using var db = await CreateAsync(server);
        await db.RecordBeatsAsync();
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.HeartbeatIntervalSeconds = 2);

        await plane.StartActiveAsync();
        // The first update belongs to the registration; four heartbeats follow it.
        await EventuallyAsync(async () => (await db.BeatsAsync()).Count >= 5, "five updates of the row");

        var beats = await db.BeatsAsync();
        Assert.All(beats, beat => Assert.InRange(beat.LeaseSeconds, 29, 31));
        // 2 s +- 20 %, plus the time of a statement.
        Assert.All(
            beats.Zip(beats.Skip(1), (from, to) => (to.At - from.At).TotalSeconds),
            gap => Assert.InRange(gap, 1.5, 2.8));
    }

    [Fact]
    [Trait("Req", "CTL-011")]
    public async Task Heartbeat_OfAnExpiredButActiveRow_RenewsIt()
    {
        await using var db = await CreateAsync(server);
        // No reaper, which would mark the expired row dead.
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.ReaperReconnectGrace = Hour);
        await plane.StartActiveAsync();
        var instance = plane.State.InstanceId;

        await db.SetTimeAsync("instances", "lease_expires_at", -3600);

        await EventuallyAsync(
            async () => await db.SecondsFromNowAsync("instances", "lease_expires_at") > 20, "the renewal");
        Assert.Equal(instance, plane.State.InstanceId);
        Assert.False(plane.State.IsFenced);
        Assert.Equal(["active"], await db.Admin.RowsAsync("SELECT state FROM mcptasks.instances"));
    }

    [Fact]
    [Trait("Req", "CTL-011")]
    public async Task Heartbeat_HeldUp_IsNotOverlappedByAnother()
    {
        await using var db = await CreateAsync(server);
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.ControlStatementTimeout = TimeSpan.FromSeconds(10));
        await plane.StartActiveAsync();
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("instances");

        // Three heartbeat intervals while the first of them cannot end.
        var most = 0L;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(3.5))
        {
            most = Math.Max(most, await db.BlockedHeartbeatsAsync());
            await Task.Delay(TimeSpan.FromMilliseconds(50), Token);
        }

        Assert.Equal(1, most);
    }

    [Fact]
    [Trait("Req", "CTL-011")]
    [Trait("Req", "CTL-015")]
    public async Task Heartbeat_AfterClaims_ReportsThemAlsoUnderANewRegistration()
    {
        await using var db = await CreateAsync(server);
        for (var i = 0; i < 3; i++)
        {
            await db.EnqueueAsync();
        }

        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.ReaperReconnectGrace = Hour);
        plane.Catalog.ToolNames = [Tool];
        await plane.StartActiveAsync();
        var old = plane.State.InstanceId;
        await EventuallyAsync(
            async () => await db.CountAsync("instances", $"instance_id = '{old}' AND claims_15m = 3") == 1,
            "the claims in the row");

        // As the reaper would: the next heartbeat updates no row.
        await db.EndInstanceAsync(old, "expired");

        await EventuallyAsync(
            async () => await db.CountAsync(
                "instances", $"instance_id <> '{old}' AND state = 'active' AND claims_15m = 3") == 1,
            "the claims in the new row");
    }

    [Fact]
    [Trait("Req", "CTL-011")]
    [Trait("Req", "CTL-015")]
    public async Task Fence_ByARowAlreadyDead_RegistersAnewAndLeavesTheDeadRow()
    {
        // About 25 years ago: no renewal could leave such a lease.
        const int LongAgo = -800_000_000;
        await using var db = await CreateAsync(server);
        await using var plane = new RunningControlPlane(
            db.Database.App, options => options.ReaperReconnectGrace = Hour);
        await plane.StartActiveAsync();
        var old = plane.State.InstanceId;

        await db.Admin.ExecuteAsync(
            "UPDATE mcptasks.instances SET state = 'dead', dead_reason = 'expired', " +
            $"lease_expires_at = '2000-01-01T00:00:00' WHERE instance_id = '{old}'");

        await UntilAsync(
            () => plane.State.InstanceId != old && plane.State.IsActive && !plane.State.IsFenced,
            "a new registration");
        Assert.Equal(
            ["dead|expired"],
            await db.Admin.RowsAsync(
                $"SELECT state, dead_reason FROM mcptasks.instances WHERE instance_id = '{old}'"));
        Assert.True(
            await db.SecondsFromNowAsync("instances", "lease_expires_at", $"instance_id = '{old}'") < LongAgo / 2);
        Assert.Equal(
            [$"{plane.State.InstanceId}"],
            await db.Admin.RowsAsync("SELECT instance_id FROM mcptasks.instances WHERE state = 'active'"));
    }

    [Fact]
    [Trait("Req", "CTL-015")]
    public async Task Fence_ByTheWatchdog_MarksTheOldRowFencedRegistersAnewAndLeavesItsTasks()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();
        // No reaper: only the instance itself could move the task.
        await using var plane = new RunningControlPlane(db.Database.App, options =>
        {
            options.SelfFenceAfterSeconds = 3;
            options.ReaperReconnectGrace = Hour;
        });
        plane.Catalog.ToolNames = [Tool];
        await plane.StartActiveAsync();
        await UntilAsync(() => !plane.Executor.Started.IsEmpty, "the claim");
        plane.Catalog.ToolNames = [];
        var old = plane.State.InstanceId;

        // Every renewal of the old row fails; the database stays reachable.
        await db.RefuseInstanceUpdatesAsync(old);

        await UntilAsync(
            () => plane.State.InstanceId != old && plane.State.IsActive && !plane.State.IsFenced,
            "a new registration");
        await EventuallyAsync(
            async () => await db.CountAsync(
                "instances", $"instance_id = '{old}' AND state = 'dead' AND dead_reason = 'fenced'") == 1,
            "the old row marked fenced");
        Assert.Equal(
            ["active"],
            await db.Admin.RowsAsync(
                $"SELECT state FROM mcptasks.instances WHERE instance_id = '{plane.State.InstanceId}'"));
        Assert.Equal(
            [$"{task}|working|{old}"],
            await db.Admin.RowsAsync("SELECT task_id, status, instance_id FROM mcptasks.active_tasks"));
        Assert.Empty(plane.Executor.Failed);
    }

    [Theory]
    [Trait("Req", "CTL-002")]
    [InlineData(null)]
    [InlineData(1.0)]
    public async Task ControlStatement_HeldUpByAnAnsweringServer_TimesOutAfterTheConfiguredTime(
        double? configured)
    {
        await using var db = await CreateAsync(server);
        await using var plane = new RunningControlPlane(db.Database.App, options =>
        {
            if (configured is { } seconds)
            {
                options.ControlStatementTimeout = TimeSpan.FromSeconds(seconds);
            }
        });
        var timeout = configured ?? 2.0;
        await plane.StartActiveAsync();
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("instances");

        // The longest age each blocked statement was seen at, by its start.
        var ages = new Dictionary<string, double>();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds((3 * timeout) + 2))
        {
            foreach (var (key, age) in await db.BlockedStatementsAsync())
            {
                ages[key] = Math.Max(age, ages.GetValueOrDefault(key));
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), Token);
        }

        Assert.True(ages.Count >= 2, $"{ages.Count} blocked statements: none timed out and was followed.");
        Assert.InRange(ages.Values.Max(), timeout - 0.4, timeout + 0.6);

        // The instance carries on once the statements can end again.
        var held = await db.Admin.ScalarAsync<DateTime>("SELECT lease_expires_at FROM mcptasks.instances");
        await holding.RollbackAsync();
        await EventuallyAsync(
            async () => await db.Admin.ScalarAsync<DateTime>(
                "SELECT lease_expires_at FROM mcptasks.instances") > held,
            "a renewal");
        Assert.False(plane.State.IsFenced);
    }

    [Fact]
    [Trait("Req", "CTL-002")]
    [Trait("Server", "Own")]
    public async Task Fence_WhileAControlCallAgainstASilentServerHasNotReturned_IsNotLate()
    {
        await using var db = await CreateAsync(server);
        var forwarder = Forwarder(db.Database.App, out var through);
        await using var plane = db.PlaneWithControlThrough(
            through,
            options =>
            {
                options.LeaseSeconds = 6;
                options.SelfFenceAfterSeconds = 3;
            });
        try
        {
            await plane.StartActiveAsync();
            var clock = Stopwatch.StartNew();

            forwarder.FallSilent();

            await UntilAsync(() => plane.State.IsFenced, "the fence");
            // The client limit of a round trip is longer than this on either provider.
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }
        finally
        {
            // Ends the calls under way, so that the instance can stop.
            await forwarder.DisposeAsync();
        }
    }

    private static IEnumerable<TimeSpan> Gaps(IReadOnlyList<long> timestamps) =>
        timestamps.Zip(timestamps.Skip(1), (from, to) => Stopwatch.GetElapsedTime(from, to));
}
