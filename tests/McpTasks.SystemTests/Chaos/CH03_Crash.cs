using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Chaos;

/// <summary>
/// CH-03 Crash: <c>docker compose kill app1</c> with work running and queued. Pass criteria: app1's running
/// tasks failed (<c>instance_dead</c>) within lease + tick; queued tasks completed by app2.
/// </summary>
[Collection(SystemSuite.Name)]
[Trait("Category", "System")]
[Trait("Scenario", "CH-03")]
public sealed class CH03_Crash
{
    private const int Slots = 10;
    private const int QueuedSubmitted = 40;

    // Library defaults (architecture §10): lease 90 s, reaper tick 5 s with 20 % jitter.
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan LongestTick = TimeSpan.FromSeconds(6);

    [Theory]
    [MemberData(nameof(Providers.All), MemberType = typeof(Providers))]
    [Trait("Req", "CTL-032")]
    [Trait("Req", "CTL-033")]
    [Trait("Req", "CTL-037")]
    public async Task Crash_WithRunningAndQueuedWork_RunningFailAndQueuedCompleteElsewhere(string provider)
    {
        SystemTarget.RequireSupported("CH-03", provider);
        var cancellationToken = TestContext.Current.CancellationToken;
        var report = new ScenarioReport("CH-03", provider);
        await using var deployment = await Deployment.CreateAsync(
            report,
            provider,
            new Dictionary<string, string> { ["Tasks__MaxConcurrentTasks"] = $"{Slots}" },
            null,
            cancellationToken);
        using var client = new McpClient();

        // app1 alone first, so that its tasks are certainly its own.
        await deployment.UpAsync(cancellationToken, "app1");
        var onApp1 = await client.CreateSleepTasksAsync([deployment.App1], "ch03-app1", Slots, 600, cancellationToken);
        var app1 = (await deployment.ActiveInstancesAsync(cancellationToken))["app1"];
        await Wait.UntilAsync(
            async () => await deployment.WorkingCountAsync(app1, cancellationToken) == Slots,
            TimeSpan.FromSeconds(30),
            "app1 runs all its tasks",
            cancellationToken);

        await deployment.UpAsync(cancellationToken, "app2");
        var app2 = (await deployment.ActiveInstancesAsync(cancellationToken))["app2"];
        var queued = await client.CreateSleepTasksAsync(
            [deployment.App2], "ch03-queued", QueuedSubmitted, 10, cancellationToken);
        await Wait.UntilAsync(
            async () => await deployment.WorkingCountAsync(app2, cancellationToken) == Slots,
            TimeSpan.FromSeconds(30),
            "app2 runs a full set of tasks",
            cancellationToken);

        var runningAtKill = await deployment.WorkingCountAsync(app1, cancellationToken);
        var queuedIds = await deployment.QueuedIdsAsync(cancellationToken);
        var leaderId = await deployment.ScalarAsync(deployment.Database.LeaderSql, cancellationToken);
        var killedAt = await deployment.DatabaseNowAsync(cancellationToken);
        await deployment.KillAsync("app1", cancellationToken);
        var killReturnedAt = await deployment.DatabaseNowAsync(cancellationToken);
        var leaseEnd = await deployment.LeaseEndAsync(app1, cancellationToken);
        var leader = leaderId == app1 ? "app1 (the instance killed)" : leaderId == app2 ? "app2" : leaderId;
        report.Line($"Killed app1 at {killedAt:O} (command returned after {(killReturnedAt - killedAt).TotalSeconds:F1} s); " +
            $"running on app1: {runningAtKill}; queued: {queuedIds.Count}; leader at the kill: {leader}; " +
            $"app1's lease ran out {(leaseEnd - killedAt).TotalSeconds:F1} s after the kill.");
        report.Check(
            "Precondition: work running on app1 and work queued at the kill",
            runningAtKill == Slots && queuedIds.Count > 0,
            $"{runningAtKill} running on app1, {queuedIds.Count} queued");

        var all = onApp1.Concat(queued).ToList();
        await Wait.UntilAsync(
            async () =>
            {
                var done = await deployment.FinishedAsync(cancellationToken);
                return all.All(t => done.ContainsKey(t.Id));
            },
            TimeSpan.FromSeconds(180),
            "every task ends",
            cancellationToken,
            TimeSpan.FromSeconds(2));
        var finished = await deployment.FinishedAsync(cancellationToken);

        // app1's running tasks.
        var crashed = onApp1.Select(t => finished[t.Id]).ToList();
        var delays = crashed.Select(t => (t.EndedAt - killedAt).TotalSeconds).ToList();
        var wire = new List<string>();
        foreach (var task in onApp1)
        {
            var reply = await client.GetTaskAsync(deployment.App2, task.Owner, task.Id, cancellationToken);
            wire.Add($"{reply.Status}/{reply.FailureReason}");
        }

        report.Check(
            "app1's running tasks failed (instance_dead)",
            wire.All(w => w == "failed/instance_dead")
                && crashed.All(t => t.Status == "failed" && t.Reason == "instance_dead" && t.InstanceId == app1),
            $"tasks/get on app2: {string.Join(", ", wire.GroupBy(w => w).Select(g => $"{g.Key}: {g.Count()}"))}");
        report.Check(
            $"... within lease + tick ({Lease.TotalSeconds} s + at most {LongestTick.TotalSeconds} s after the kill)",
            delays.Max() <= (Lease + LongestTick).TotalSeconds,
            $"ended {delays.Min():F1} to {delays.Max():F1} s after the kill, " +
            $"{(crashed.Max(t => t.EndedAt) - leaseEnd).TotalSeconds:F1} s after the lease ran out");

        // Queued tasks.
        var waiting = queued.Where(t => queuedIds.Contains(t.Id)).ToList();
        var completedByApp2 = 0;
        var started = ToolEvent.Parse(await deployment.LogsAsync("app2", cancellationToken))
            .Where(e => e.Name == ToolEvent.Started)
            .ToLookup(e => e.Marker);
        foreach (var task in waiting)
        {
            var reply = await client.GetTaskAsync(deployment.App2, task.Owner, task.Id, cancellationToken);
            if (reply.Status == "completed"
                && reply.ResultText == $"slept 10 s on app2; marker={task.Marker}"
                && finished[task.Id].InstanceId == app2
                && started[task.Marker].Count() == 1)
            {
                completedByApp2++;
            }
        }

        report.Check(
            "queued tasks completed by app2",
            completedByApp2 == waiting.Count,
            $"{completedByApp2} of {waiting.Count} queued tasks completed on app2, each started once; " +
            $"the last {(waiting.Max(t => finished[t.Id].EndedAt) - killedAt).TotalSeconds:F1} s after the kill");
        report.Line("All finished tasks: " + TaskStore.Summary(finished.Values));
        report.AssertAllPassed();
    }
}
