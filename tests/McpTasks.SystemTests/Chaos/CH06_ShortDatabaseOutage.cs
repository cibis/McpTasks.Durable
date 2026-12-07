using System.Diagnostics;
using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Chaos;

/// <summary>
/// CH-06 Short database outage: restart the database for 30–60 s. Pass criteria: zero tasks failed.
/// Run at both ends of the range, with tasks running across the outage, tasks whose tools end during it and
/// tasks queued throughout. The matrix's "SQL Server: also an AG failover where available" is not run: the
/// Compose profile has no availability group.
/// </summary>
[Collection(SystemSuite.Name)]
[Trait("Category", "System")]
[Trait("Scenario", "CH-06")]
public sealed class CH06_ShortDatabaseOutage
{
    private const int Slots = 15;
    private const int AcrossOutage = 10;
    private const int EndingInOutage = 20;
    private const int Queued = 20;

    /// <summary>
    /// Provider and the seconds between the return of the stop command and the start command. The outage is
    /// longer by what the stop and the database's start take, which is more on SQL Server.
    /// </summary>
    public static TheoryData<string, int> Outages()
    {
        var data = new TheoryData<string, int>
        {
            { "postgres", 30 },
            { "postgres", 55 },
            { "sqlserver", 22 },
            { "sqlserver", 42 },
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(Outages))]
    [Trait("Req", "CTL-011")]
    [Trait("Req", "HST-020")]
    public async Task ShortOutage_WithRunningEndingAndQueuedWork_NoTaskFails(string provider, int secondsHeldDown)
    {
        SystemTarget.RequireSupported("CH-06", provider);
        var cancellationToken = TestContext.Current.CancellationToken;
        var report = new ScenarioReport($"CH-06-{secondsHeldDown}s", provider);
        await using var deployment = await Deployment.CreateAsync(
            report,
            provider,
            new Dictionary<string, string> { ["Tasks__MaxConcurrentTasks"] = $"{Slots}" },
            null,
            cancellationToken);
        using var client = new McpClient();
        await deployment.UpAsync(cancellationToken, "app1", "app2");
        Uri[] apps = [deployment.App1, deployment.App2];
        var before = await deployment.ActiveInstancesAsync(cancellationToken);

        var across = await client.CreateSleepTasksAsync(apps, "ch06-across", AcrossOutage, 150, cancellationToken);
        var ending = await client.CreateSleepTasksAsync(apps, "ch06-ending", EndingInOutage, 30, cancellationToken);
        var createdEnding = await deployment.DatabaseNowAsync(cancellationToken);
        var queued = await client.CreateSleepTasksAsync(apps, "ch06-queued", Queued, 5, cancellationToken);
        var all = across.Concat(ending).Concat(queued).ToList();
        await Task.Delay(TimeSpan.FromSeconds(8), cancellationToken);
        var running = await deployment.CountAsync(
            "select count(*) from mcptasks.active_tasks where status = 'working'", cancellationToken);
        var waiting = await deployment.QueuedCountAsync(cancellationToken);
        report.Check(
            "Precondition: work running and queued before the outage",
            running == 2 * Slots && waiting == all.Count - (2 * Slots),
            $"{running} running, {waiting} queued");

        var stoppedAt = await deployment.DatabaseNowAsync(cancellationToken);
        var outage = Stopwatch.StartNew();
        await deployment.StopAsync("db", cancellationToken);
        var health = new List<(int Live1, int Live2, int Ready1, int Ready2)>();
        var down = Stopwatch.StartNew();
        while (down.Elapsed < TimeSpan.FromSeconds(secondsHeldDown))
        {
            health.Add((
                await client.HealthAsync(deployment.App1, "live", cancellationToken),
                await client.HealthAsync(deployment.App2, "live", cancellationToken),
                await client.HealthAsync(deployment.App1, "ready", cancellationToken),
                await client.HealthAsync(deployment.App2, "ready", cancellationToken)));
            var left = TimeSpan.FromSeconds(secondsHeldDown) - down.Elapsed;
            if (left > TimeSpan.Zero)
            {
                await Task.Delay(left < TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5), cancellationToken);
            }
        }

        var startCommanded = outage.Elapsed;
        await deployment.StartAsync("db", cancellationToken);
        await Wait.UntilAsync(
            async () =>
            {
                try
                {
                    // A table read: SQL Server accepts logins before the database can be opened.
                    await deployment.QueryAsync("select count(*) from mcptasks.instances", cancellationToken, 2);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(60),
            "the database answers again",
            cancellationToken,
            TimeSpan.FromMilliseconds(200));
        var unreachable = outage.Elapsed;
        var backAt = await deployment.DatabaseNowAsync(cancellationToken);
        report.Check(
            "Precondition: the database was away for 30-60 s",
            unreachable >= TimeSpan.FromSeconds(30) && unreachable <= TimeSpan.FromSeconds(60),
            $"{unreachable.TotalSeconds:F1} s from the stop command to the first answered query, the start command " +
            $"given {startCommanded.TotalSeconds:F1} s after the stop command (start of the tools' " +
            $"30 s runs: about {(stoppedAt - createdEnding).TotalSeconds:F0} s before the stop)");

        await Wait.UntilAsync(
            async () => await deployment.ActiveCountAsync(cancellationToken) == 0,
            TimeSpan.FromSeconds(240),
            "every task ends",
            cancellationToken,
            TimeSpan.FromSeconds(2));
        var finished = await deployment.FinishedAsync(cancellationToken);
        var wire = new List<McpReply>();
        foreach (var task in all)
        {
            wire.Add(await client.GetTaskAsync(deployment.App2, task.Owner, task.Id, cancellationToken));
        }

        var events = ToolEvent.Parse(await deployment.LogsAsync("app1", cancellationToken))
            .Concat(ToolEvent.Parse(await deployment.LogsAsync("app2", cancellationToken)))
            .ToList();
        var endedDuring = events.Count(e =>
            e.Name == ToolEvent.Ended && e.At > stoppedAt && e.At < backAt && e.Marker.StartsWith("ch06-ending", StringComparison.Ordinal));
        var starts = events.Where(e => e.Name == ToolEvent.Started).ToLookup(e => e.Marker);
        var completed = wire.Count(r => r.Status == "completed");
        report.Check(
            "Precondition: tools ended while the database was away",
            endedDuring > 0,
            $"{endedDuring} of {EndingInOutage} tools ended between the stop and the return");
        report.Check(
            "zero tasks failed",
            completed == all.Count && finished.Values.All(f => f.Status == "completed"),
            $"tasks/get: {string.Join(", ", wire.GroupBy(r => r.Status + (r.FailureReason is null ? "" : "/" + r.FailureReason)).Select(g => $"{g.Key}: {g.Count()}"))}; " +
            $"finished_tasks: {TaskStore.Summary(finished.Values)}");
        var resultsRight = all.Zip(wire).Count(p => p.Second.ResultText?.EndsWith($"marker={p.First.Marker}", StringComparison.Ordinal) == true);
        report.Check(
            "every task has its own result and its tool ran once",
            resultsRight == all.Count && all.All(t => starts[t.Marker].Count() == 1),
            $"{resultsRight} of {all.Count} results; {all.Count(t => starts[t.Marker].Count() == 1)} tools started exactly once");

        var after = await deployment.ActiveInstancesAsync(cancellationToken);
        using var http = new HttpClient();
        var fences = 0.0;
        foreach (var app in apps)
        {
            fences += (await Metrics.ReadAsync(http, app, cancellationToken)).Total("mcptasks.fence.events");
        }

        report.Check(
            "no instance fenced or was replaced",
            fences == 0 && after["app1"] == before["app1"] && after["app2"] == before["app2"],
            $"fence events {fences}; instance IDs " +
            (after["app1"] == before["app1"] && after["app2"] == before["app2"] ? "unchanged" : "changed"));
        report.Check(
            "/health/live stayed healthy while the database was away (HST-020)",
            health.All(h => h.Live1 == 200 && h.Live2 == 200),
            $"{health.Count} samples per app; not 200: {health.Count(h => h.Live1 != 200) + health.Count(h => h.Live2 != 200)}; " +
            $"/health/ready answered {string.Join(',', health.SelectMany(h => new[] { h.Ready1, h.Ready2 }).Distinct())}");
        report.AssertAllPassed();
    }
}
