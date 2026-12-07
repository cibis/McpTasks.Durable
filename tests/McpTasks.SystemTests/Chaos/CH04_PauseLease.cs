using System.Text.RegularExpressions;
using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Chaos;

/// <summary>
/// CH-04 Pause past lease: <c>docker compose pause app1</c> for lease + 30 s. Pass criteria: no writes or tool
/// activity from app1 after its self-fence (the moment it actually fences, not the deadline that passed while it
/// was paused); new instance ID.
/// </summary>
/// <remarks>
/// A paused process fences only when it runs again; its self-fence deadline passes during the pause. The
/// moment it fenced is observed as the first cancellation of one of its tools (the library's log messages are
/// not part of the sample server's contract). Writes are judged twice: by the task rows, and by what the
/// database logged from app1.
/// </remarks>
[Collection(SystemSuite.Name)]
[Trait("Category", "System")]
[Trait("Scenario", "CH-04")]
public sealed partial class CH04_PauseLease
{
    private const int LongTasks = 5;
    private const int TasksEndingDuringPause = 5;

    // Library defaults (architecture §10).
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SelfFenceAfter = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan Pause = Lease + TimeSpan.FromSeconds(30);

    [Theory]
    [MemberData(nameof(Providers.All), MemberType = typeof(Providers))]
    [Trait("Req", "CTL-012")]
    [Trait("Req", "CTL-014")]
    [Trait("Req", "CTL-015")]
    [Trait("Req", "EXE-005")]
    [Trait("Req", "EXE-007")]
    public async Task Pause_PastTheLease_InstanceFencesAndWritesNothingUnderItsOldId(string provider)
    {
        SystemTarget.RequireSupported("CH-04", provider);
        var cancellationToken = TestContext.Current.CancellationToken;
        var report = new ScenarioReport("CH-04", provider);
        await using var deployment = await Deployment.CreateAsync(
            report, provider, new Dictionary<string, string>(), null, cancellationToken);
        using var client = new McpClient();

        await deployment.UpAsync(cancellationToken, "app1");
        await deployment.EnableStatementLogAsync(cancellationToken);
        var longTasks = await client.CreateSleepTasksAsync(
            [deployment.App1], "ch04-long", LongTasks, 600, cancellationToken);
        var endingTasks = await client.CreateSleepTasksAsync(
            [deployment.App1], "ch04-ends", TasksEndingDuringPause, 60, cancellationToken);
        var tasks = longTasks.Concat(endingTasks).ToList();
        var markers = tasks.Select(t => t.Marker).ToHashSet();
        var oldId = (await deployment.ActiveInstancesAsync(cancellationToken))["app1"];
        await Wait.UntilAsync(
            async () => await deployment.WorkingCountAsync(oldId, cancellationToken) == tasks.Count,
            TimeSpan.FromSeconds(30),
            "app1 runs all the tasks",
            cancellationToken);
        await deployment.UpAsync(cancellationToken, "app2");
        await Task.Delay(TimeSpan.FromSeconds(8), cancellationToken);
        report.Line(await ClockOffsetAsync(deployment, cancellationToken));

        var pausedAt = await deployment.DatabaseNowAsync(cancellationToken);
        await deployment.PauseAsync("app1", cancellationToken);
        var leaseEnd = await deployment.LeaseEndAsync(oldId, cancellationToken);
        var fenceDeadline = leaseEnd - Lease + SelfFenceAfter;
        report.Line($"Paused app1 at {pausedAt:O}; its self-fence deadline is {(fenceDeadline - pausedAt).TotalSeconds:F1} s " +
            $"and its lease end {(leaseEnd - pausedAt).TotalSeconds:F1} s after that.");
        await Task.Delay(Pause, cancellationToken);

        var rowsBefore = await RowsOfAsync(deployment, oldId, cancellationToken);
        var finishedBefore = await deployment.FinishedAsync(cancellationToken);
        var unpausedAt = await deployment.DatabaseNowAsync(cancellationToken);
        await deployment.UnpauseAsync("app1", cancellationToken);
        report.Line($"Unpaused app1 after {(unpausedAt - pausedAt).TotalSeconds:F1} s; the self-fence deadline had passed " +
            $"{(unpausedAt - fenceDeadline).TotalSeconds:F1} s before. Finished tasks then: {TaskStore.Summary(finishedBefore.Values)}.");
        report.Check(
            $"Precondition: paused for lease + 30 s ({Pause.TotalSeconds} s), reaped by app2 meanwhile",
            unpausedAt - pausedAt >= Pause
                && tasks.All(t => finishedBefore.TryGetValue(t.Id, out var f) && f.Reason == "instance_dead"),
            $"{(unpausedAt - pausedAt).TotalSeconds:F1} s; {tasks.Count(t => finishedBefore.ContainsKey(t.Id))} of {tasks.Count} tasks ended");

        string? newId = null;
        await Wait.UntilAsync(
            async () => (await deployment.ActiveInstancesAsync(cancellationToken)).TryGetValue("app1", out newId) && newId != oldId,
            TimeSpan.FromSeconds(30),
            "app1 registers a new instance ID",
            cancellationToken);
        var registeredAt = await deployment.DatabaseNowAsync(cancellationToken);
        // Long enough for any late write or tool tick: the tools tick every second, the final-move retry backs off to 5 s.
        await Task.Delay(TimeSpan.FromSeconds(45), cancellationToken);

        // Tool activity.
        var events = ToolEvent.Parse(await deployment.LogsAsync("app1", cancellationToken))
            .Where(e => markers.Contains(e.Marker) && e.At >= unpausedAt)
            .ToList();
        var ends = events.Where(e => e.Name == ToolEvent.Ended).ToList();
        DateTime? fencedAt = ends.Where(e => e.Outcome == "cancelled").Select(e => (DateTime?)e.At).Min();
        var activity = events.Where(e => e.Name != ToolEvent.Ended).ToList();
        var afterFence = activity.Where(e => fencedAt is null || e.At > fencedAt).ToList();
        report.Line($"After the unpause, before the fence: {activity.Count - afterFence.Count} tool_tick/tool_started lines of app1's old tasks.");
        report.Line("tool_ended after the unpause: " + string.Join(", ", ends
            .GroupBy(e => e.Outcome)
            .Select(g => $"{g.Key}: {g.Count()} ({g.Min(e => (e.At - unpausedAt).TotalSeconds):F3} to " +
                $"{g.Max(e => (e.At - unpausedAt).TotalSeconds):F3} s after the unpause)")));
        report.Check(
            "no tool activity from app1 after its self-fence",
            fencedAt is not null && afterFence.Count == 0 && ends.Select(e => e.Marker).Distinct().Count() == tasks.Count,
            $"fence observed {(fencedAt - unpausedAt)?.TotalSeconds:F3} s after the unpause; {afterFence.Count} tool lines after it; " +
            $"{ends.Select(e => e.Marker).Distinct().Count()} of {tasks.Count} tools ended");

        // Writes: what changed in the tables.
        var rowsAfter = await RowsOfAsync(deployment, oldId, cancellationToken);
        var changed = rowsAfter.Except(rowsBefore).Count() + rowsBefore.Except(rowsAfter).Count();
        report.Check(
            "no writes from app1 after its self-fence: no task row of the old instance ID added, changed or removed",
            changed == 0,
            $"{rowsBefore.Count} rows before the unpause, {rowsAfter.Count} 45 s after the new registration, {changed} differences");

        // Writes: what app1 sent. It alone reaches the database through Toxiproxy.
        var statements = await deployment.StatementsOfApp1Async(cancellationToken);
        var writesBefore = statements.Count(s => s.At < pausedAt && NamesInstance(s, oldId)
            && TaskTables().IsMatch(s.Text) && deployment.IsWrite(s));
        report.Check(
            "Precondition: the statement log shows app1's writes to task tables under the old ID before the pause",
            writesBefore > 0,
            $"{writesBefore} such statements of {statements.Count} logged statements of app1");
        var fromApp1 = statements.Where(s => s.At >= unpausedAt).ToList();
        var underOldId = fromApp1.Where(s => NamesInstance(s, oldId) && deployment.IsWrite(s)).ToList();
        foreach (var statement in underOldId)
        {
            report.Line($"Write statement under the old ID, {(statement.At - unpausedAt).TotalSeconds:F3} s after the unpause: {Shorten(statement.Text)}");
        }

        var onTasks = underOldId.Where(s => TaskTables().IsMatch(s.Text)).ToList();
        // On the database's own clock, for comparison: the instance marks its old row only after it fenced.
        var marked = underOldId
            .Where(s => !TaskTables().IsMatch(s.Text) && s.Text.Contains("fenced", StringComparison.Ordinal))
            .Select(s => (DateTime?)s.At)
            .Min();
        report.Line($"app1's update marking its old row fenced: {(marked - unpausedAt)?.TotalSeconds:F3} s after the unpause" +
            $" ({(marked - fencedAt)?.TotalMilliseconds:F1} ms after the first tool cancellation, across the two clocks).");
        foreach (var statement in onTasks)
        {
            report.Line($"  task write under the old ID: {(statement.At - fencedAt)?.TotalMilliseconds:F1} ms from the first tool " +
                $"cancellation, {(statement.At - marked)?.TotalMilliseconds:F1} ms from the fenced update (negative: before)");
        }

        var late = onTasks.Where(s => fencedAt is null || s.At > fencedAt).ToList();
        var lateness = fencedAt is not null && late.Count > 0
            ? $", starting {late.Min(s => (s.At - fencedAt.Value).TotalMilliseconds):F1} to " +
              $"{late.Max(s => (s.At - fencedAt.Value).TotalMilliseconds):F1} ms after it"
            : string.Empty;
        report.Check(
            "no writes from app1 after its self-fence: no write statement on a task table under the old ID after it",
            fencedAt is not null && fromApp1.Count > 0 && late.Count == 0,
            $"{fromApp1.Count} statements from app1 after the unpause; {onTasks.Count} writes to task tables under the old ID, " +
            $"{late.Count} of them after the fence{lateness}");

        var ready = await client.HealthAsync(deployment.App1, "ready", cancellationToken);
        report.Check(
            "new instance ID",
            newId is not null && newId != oldId && ready == 200,
            $"{oldId} -> {newId}, seen {(registeredAt - unpausedAt).TotalSeconds:F1} s after the unpause; /health/ready {ready}");

        using var http = new HttpClient();
        var metrics = await Metrics.ReadAsync(http, deployment.App1, cancellationToken);
        report.Line("app1 mcptasks.fence.events: " + string.Join(", ", metrics.Of("mcptasks.fence.events")
            .Select(s => $"{string.Join(';', s.Tags.Select(t => $"{t.Key}={t.Value}"))}: {s.Value}")));
        report.AssertAllPassed();
    }

    /// <summary>Every task row naming the instance, with what shows that it was written.</summary>
    private static async Task<HashSet<string>> RowsOfAsync(
        Deployment deployment, string instanceId, CancellationToken cancellationToken)
    {
        var rows = await deployment.QueryAsync(
            deployment.Database.RowsOfInstanceSql(instanceId), cancellationToken);
        return rows.Select(r => string.Join('|', r)).ToHashSet();
    }

    private static bool NamesInstance(LoggedStatement statement, string instanceId) =>
        statement.Text.Contains(instanceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How far the database's clock, which stamps the logged statements, is from the container clock, which
    /// stamps the tool log. Each reading of the database clock lies between two readings of <c>date</c> around
    /// the query, which bounds the offset; several samples narrow the bounds.
    /// </summary>
    private static async Task<string> ClockOffsetAsync(Deployment deployment, CancellationToken cancellationToken)
    {
        const int Samples = 20;
        const string Date = "date -u +%Y-%m-%dT%H:%M:%S.%6N";
        var command = string.Join(' ', deployment.Database.QueryCommand(deployment.Database.NowSql, 30)
            .Select(a => "'" + a.Replace("'", "'\\''", StringComparison.Ordinal) + "'"));
        var result = await deployment.ExecAsync(
            "db",
            ["sh", "-c", $"i=0; while [ $i -lt {Samples} ]; do {Date}; {command}; {Date}; i=$((i+1)); done"],
            TimeSpan.FromMinutes(1),
            cancellationToken);
        var times = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => Deployment.ParseUtc(l.Trim()))
            .Chunk(3)
            .ToList();
        var lowest = times.Max(t => (t[1] - t[2]).TotalMilliseconds);
        var highest = times.Min(t => (t[1] - t[0]).TotalMilliseconds);
        return $"Clocks: database clock minus container clock between {lowest:F1} and {highest:F1} ms " +
            $"({times.Count} samples).";
    }

    private static string Shorten(string text)
    {
        var flat = Spaces().Replace(text, " ");
        return flat.Length <= 400 ? flat : flat[..400] + " ...";
    }

    [GeneratedRegex("active_tasks|finished_tasks|input_requests", RegexOptions.IgnoreCase)]
    private static partial Regex TaskTables();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
