namespace McpTasks.SystemTests.Infrastructure;

/// <summary>A task a test created: its ID, its owner and the marker of its tool call.</summary>
public sealed record CreatedTask(string Id, string Owner, string Marker);

/// <summary>A row of <c>finished_tasks</c> (architecture §5).</summary>
public sealed record FinishedTask(string Id, string Status, string Reason, string InstanceId, DateTime EndedAt);

/// <summary>
/// Reads of the task tables (architecture §5; deploy/compose/README.md, "Looking into the database"),
/// for what MCP cannot show: which instance ran a task and when it ended.
/// </summary>
public static class TaskStore
{
    public static async Task<IReadOnlyDictionary<string, FinishedTask>> FinishedAsync(
        this Deployment deployment, CancellationToken cancellationToken)
    {
        var database = deployment.Database;
        var rows = await deployment.QueryAsync(
            $"""
             select {database.TaskId("task_id")}, status, coalesce(terminal_reason, ''),
                    coalesce({database.InstanceId("instance_id")}, ''), {database.Utc("ended_at")}
             from mcptasks.finished_tasks
             """,
            cancellationToken);
        return rows
            .Select(r => new FinishedTask(r[0], r[1], r[2], r[3], Deployment.ParseUtc(r[4])))
            .ToDictionary(t => t.Id);
    }

    public static async Task<HashSet<string>> QueuedIdsAsync(
        this Deployment deployment, CancellationToken cancellationToken) =>
        (await deployment.QueryAsync(
            $"select {deployment.Database.TaskId("task_id")} from mcptasks.active_tasks where status = 'queued'",
            cancellationToken))
        .Select(r => r[0])
        .ToHashSet();

    public static Task<long> WorkingCountAsync(
        this Deployment deployment, string instanceId, CancellationToken cancellationToken) =>
        deployment.CountAsync(
            $"select count(*) from mcptasks.active_tasks where status = 'working' and instance_id = '{instanceId}'",
            cancellationToken);

    public static Task<long> QueuedCountAsync(this Deployment deployment, CancellationToken cancellationToken) =>
        deployment.CountAsync("select count(*) from mcptasks.active_tasks where status = 'queued'", cancellationToken);

    public static Task<long> ActiveCountAsync(this Deployment deployment, CancellationToken cancellationToken) =>
        deployment.CountAsync("select count(*) from mcptasks.active_tasks", cancellationToken);

    /// <summary>"status/reason: count" over every finished task, for the report.</summary>
    public static string Summary(IEnumerable<FinishedTask> tasks)
    {
        var groups = tasks
            .GroupBy(t => t.Reason.Length == 0 ? t.Status : $"{t.Status}/{t.Reason}")
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}: {g.Count()}");
        var text = string.Join(", ", groups);
        return text.Length == 0 ? "none" : text;
    }

    /// <summary>
    /// Creates <c>sleep</c> tasks, one owner and marker each, through the instances in turn. With
    /// <paramref name="refused"/>, a refused call (PRO-006: retryable, no task created) is reported to it and
    /// sent again after <c>retryAfterSeconds</c>; without it, a refusal fails the test.
    /// </summary>
    public static async Task<IReadOnlyList<CreatedTask>> CreateSleepTasksAsync(
        this McpClient client,
        IReadOnlyList<Uri> apps,
        string prefix,
        int count,
        int seconds,
        CancellationToken cancellationToken,
        int concurrency = 1,
        Action<McpError>? refused = null)
    {
        var tasks = new CreatedTask[count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var marker = $"{prefix}-{i}";
                var app = apps[i % apps.Count];
                if (refused is not null)
                {
                    // A task ID of the reply, or the refusal to wait for; anything else fails the test.
                    for (var attempt = 1; attempt <= 20; attempt++)
                    {
                        var reply = await client.SleepAsync(app, marker, seconds, marker, token);
                        if (reply.TaskId is { } created)
                        {
                            tasks[i] = new CreatedTask(created, marker, marker);
                            return;
                        }

                        if (reply.Error is not { RetryAfterSeconds: { } wait } error)
                        {
                            throw new InvalidOperationException(
                                $"tools/call created no task: HTTP {reply.HttpStatus} {reply.Error}");
                        }

                        refused(error);
                        await Task.Delay(TimeSpan.FromSeconds(wait), token);
                    }
                }

                var id = await client.CreateSleepAsync(app, marker, seconds, marker, token);
                tasks[i] = new CreatedTask(id, marker, marker);
            });
        return tasks;
    }
}
