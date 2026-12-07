using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Chaos;

/// <summary>
/// CH-15 No double claim: many instances claiming one queue. Pass criteria: every task claimed by exactly one
/// instance. Compose: a claim shows as the tool's <c>tool_started</c> line (sample server README, "Logs").
/// Azure: judged from the task database only.
/// </summary>
[Collection(SystemSuite.Name)]
[Trait("Category", "System")]
[Trait("Scenario", "CH-15")]
public sealed class CH15_NoDoubleClaim
{

    [Theory]
    [MemberData(nameof(Providers.All), MemberType = typeof(Providers))]
    [Trait("Req", "CTL-026")]
    public async Task ManyInstances_ClaimingOneQueue_EveryTaskClaimedByExactlyOne(string provider)
    {
        SystemTarget.RequireSupported("CH-15", provider);
        var cancellationToken = TestContext.Current.CancellationToken;
        var report = new ScenarioReport("CH-15", provider);
        // The target gives the numbers: Compose 6 instances; Azure fewer, to fit the S1 database's 90 concurrent requests.
        var limits = SystemTarget.Current.Limits;
        var extraInstances = limits.ClaimExtraInstances;
        var instanceCount = limits.ClaimInstances;
        var taskCount = limits.ClaimTasks;
        var callers = limits.ClaimCreateConcurrency;
        var settings = new Dictionary<string, string>
        {
            // The drain rate measured over 15 minutes is far too low at the start of a burst; without this,
            // admission by estimated wait would refuse most of it (PRO-003).
            ["Tasks__AdmissionMaxWait"] = "12:00:00",
        };
        if (limits.ClaimSlots is { } slots)
        {
            settings["Tasks__MaxConcurrentTasks"] = $"{slots}";
        }

        await using var deployment = await Deployment.CreateAsync(report, provider, settings, null, cancellationToken);
        report.Line($"Instances: {instanceCount} (app1, app2 and {extraInstances} extra), {taskCount} tasks, {callers} callers per creating stream, " +
            $"slots per instance: {(limits.ClaimSlots?.ToString(CultureInfo.InvariantCulture) ?? "default")}. {limits.ClaimNote()}");
        using var client = new McpClient();
        await deployment.UpAsync(
            cancellationToken, "--scale", $"app-extra={extraInstances}", "db", "migrate", "toxiproxy", "app1", "app2", "app-extra");
        var apps = new List<Uri> { deployment.App1, deployment.App2 };
        for (var i = 1; i <= extraInstances; i++)
        {
            apps.Add(await deployment.ExtraAppAsync(i, cancellationToken));
        }

        var instances = await deployment.ActiveInstancesAsync(cancellationToken);
        Assert.Equal(instanceCount, instances.Count);

        // Half of the tasks end at once and half after a second, so that slots free up unevenly.
        var watch = Stopwatch.StartNew();
        // A burst may be refused in part (shed, PRO-007); this scenario is about claims, so it sends those again.
        var refusals = new ConcurrentBag<string>();
        void Refused(McpError error) => refusals.Add(error.Reason ?? "no reason");
        var creating = Task.WhenAll(
            client.CreateSleepTasksAsync(apps, "ch15-fast", taskCount / 2, 0, cancellationToken, callers, Refused),
            client.CreateSleepTasksAsync(apps, "ch15-slow", taskCount / 2, 1, cancellationToken, callers, Refused));
        var deepest = 0L;
        while (!creating.IsCompleted)
        {
            deepest = Math.Max(deepest, await deployment.QueuedCountAsync(cancellationToken));
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        var all = (await creating).SelectMany(t => t).ToList();
        report.Line($"Created {all.Count} tasks through {instanceCount} instances in {watch.Elapsed.TotalSeconds:F1} s.");
        report.Line($"Calls refused and sent again after retryAfterSeconds: {refusals.Count}" +
            string.Concat(refusals.GroupBy(r => r).Select(g => $" ({g.Key}: {g.Count()})")) + ".");
        await Wait.UntilAsync(
            async () =>
            {
                var active = await deployment.ActiveCountAsync(cancellationToken);
                deepest = Math.Max(deepest, active);
                return active == 0;
            },
            TimeSpan.FromMinutes(6),
            "every task ends",
            cancellationToken);
        report.Line($"All ended {watch.Elapsed.TotalSeconds:F1} s after the first call; deepest backlog seen: {deepest}.");

        var finished = await deployment.FinishedAsync(cancellationToken);
        var rows = await deployment.CountAsync("select count(*) from mcptasks.finished_tasks", cancellationToken);
        // The service name on Compose (as in the server's log lines), the replica name on Azure.
        var nameOf = instances.ToDictionary(i => i.Value, i => deployment.InstanceLabel(i.Key));

        if (limits.CountsReplicasBehindAddress)
        {
            JudgeFromDatabase(report, all, finished, rows, nameOf);
            return;
        }

        var lines = new List<string>();
        foreach (var service in new[] { "app1", "app2", "app-extra" })
        {
            lines.AddRange(await deployment.LogsAsync(service, cancellationToken));
        }

        var events = ToolEvent.Parse(lines).ToList();

        var starts = events.Where(e => e.Name == ToolEvent.Started).ToLookup(e => e.Marker);
        var perInstance = events.Where(e => e.Name == ToolEvent.Started).GroupBy(e => e.Instance)
            .ToDictionary(g => g.Key, g => g.Count());
        report.Line("Tool runs per instance: " + string.Join(", ", perInstance.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Key}: {p.Value}"))));

        report.Check(
            "Precondition: many instances claimed from the queue",
            perInstance.Count == instanceCount,
            $"{perInstance.Count} of {instanceCount} instances ran tasks");

        var never = all.Count(t => !starts[t.Marker].Any());
        var twice = all.Count(t => starts[t.Marker].Count() > 1);
        var matching = all.Count(t =>
            finished.TryGetValue(t.Id, out var f)
            && nameOf.TryGetValue(f.InstanceId, out var name)
            && starts[t.Marker].Count() == 1
            && starts[t.Marker].First().Instance == name);
        report.Check(
            "every task claimed by exactly one instance",
            never == 0 && twice == 0 && matching == all.Count && rows == all.Count
                && events.Count(e => e.Name == ToolEvent.Started) == all.Count,
            $"{all.Count} tasks, {events.Count(e => e.Name == ToolEvent.Started)} tool runs; never run: {never}; run more than once: {twice}; " +
            $"stored owner equals the instance that ran it: {matching}; finished rows: {rows}");
        report.Check(
            "every task completed",
            finished.Values.All(f => f.Status == "completed"),
            TaskStore.Summary(finished.Values));
        report.AssertAllPassed();
    }

    /// <summary>
    /// Azure: the task database is the only evidence. Every created task has exactly one finished row with one stored
    /// instance. What the rows cannot show (the runs of the tool body) is reported as not checked and counts neither
    /// as a pass nor as a failure.
    /// </summary>
    private static void JudgeFromDatabase(
        ScenarioReport report,
        List<CreatedTask> all,
        IReadOnlyDictionary<string, FinishedTask> finished,
        long rows,
        Dictionary<string, string> nameOf)
    {
        var owners = all
            .Select(t => finished.TryGetValue(t.Id, out var f) && !string.IsNullOrEmpty(f.InstanceId) ? f.InstanceId : null)
            .ToList();
        var stored = owners.Count(o => o is not null);
        var perInstance = owners.Where(o => o is not null).GroupBy(o => o!)
            .ToDictionary(g => nameOf.TryGetValue(g.Key, out var name) ? name : g.Key, g => g.Count());
        report.Line("Tasks run per instance (stored owner): " + string.Join(", ", perInstance.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Key}: {p.Value}"))));
        report.Check(
            "Precondition: at least two instances ran tasks",
            owners.Where(o => o is not null).Distinct().Count() >= 2,
            $"{owners.Where(o => o is not null).Distinct().Count()} distinct instances stored");
        report.Check(
            "every task claimed by exactly one instance",
            stored == all.Count && rows == all.Count,
            $"{all.Count} tasks; with exactly one stored instance: {stored}; finished rows: {rows}");
        report.Check(
            "every task completed",
            finished.Values.All(f => f.Status == "completed"),
            TaskStore.Summary(finished.Values));
        report.Line("not checked on Azure: no task's tool ran more than once");
        report.Line("not checked on Azure: the stored instance of each task is the one that ran its tool");
        report.AssertAllPassed();
    }
}
