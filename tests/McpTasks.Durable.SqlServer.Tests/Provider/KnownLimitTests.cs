using System.Collections.Concurrent;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Provider;

/// <summary>
/// The documented known limit of the SQL Server spec: a move beside a reaper batch, or two reapers,
/// can end with a deadlock or a lock timeout; nothing is written and a later attempt does the work.
/// </summary>
public sealed class KnownLimitTests(SqlServerServer server) : IServerTests
{
    // Deadlock victim, lock timeout, command timeout.
    private static readonly int[] Allowed = [1205, 1222, -2];

    private static readonly ReaperMoveRequest Reap = new(500, Hour, Hour);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SQL-009")]
    public async Task Sweep_MeetingALockedInputRequest_WritesNothingAndALaterRunMovesEveryTask()
    {
        await using var db = await CreateAsync(server);
        var first = await db.RegisterAsync();
        var second = await db.RegisterAsync();
        var free = await db.ClaimNewAsync(first);
        var held = await db.ClaimNewAsync(second);
        await db.AskAsync(free, first, Guid.NewGuid());
        await db.AskAsync(held, second, Guid.NewGuid());
        await db.EndInstanceAsync(first, "fenced");
        await db.EndInstanceAsync(second, "drained");
        await using var holding = await db.BeginAsync();
        // The task rows stay free, so the sweep does not skip them: the cascade meets the lock.
        await holding.LockRowsAsync("input_requests", $"task_id = '{held}'");

        var failure = await Assert.ThrowsAsync<SqlException>(() => SweepAsync(db));

        Assert.Contains(failure.Number, Allowed);
        Assert.Equal(
            (2L, 0L, 2L),
            (await db.CountAsync("active_tasks"),
                await db.CountAsync("finished_tasks"),
                await db.CountAsync("input_requests")));
        await holding.RollbackAsync();
        var swept = await SweepAsync(db);
        Assert.Equal((0, 1, 1), (swept.InstanceDead, swept.Fenced, swept.Drained));
        Assert.Equal(new[] { free, held }.Order(), swept.Tasks.Select(task => task.TaskId).Order());
        Assert.Equal(
            (0L, 2L, 0L),
            (await db.CountAsync("active_tasks"),
                await db.CountAsync("finished_tasks"),
                await db.CountAsync("input_requests")));
    }

    [Fact]
    [Trait("Req", "SQL-002")]
    public async Task Move_MeetingALockedInputRequest_WritesNothingAndTheNextAttemptMovesTheTask()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(instance);
        await db.AskAsync(task, instance, Guid.NewGuid());
        await using var holding = await db.BeginAsync();
        await holding.LockRowsAsync("input_requests");

        var failure = await Assert.ThrowsAsync<SqlException>(() => db.MoveAsync(task));

        Assert.Contains(failure.Number, Allowed);
        Assert.Equal((1L, 0L), (await db.CountAsync("active_tasks"), await db.CountAsync("finished_tasks")));
        await holding.RollbackAsync();
        Assert.Equal(MoveOutcome.Moved, await db.MoveAsync(task));
        Assert.Equal(0, await db.CountAsync("input_requests"));
    }

    [Fact]
    [Trait("Req", "SQL-009")]
    [Trait("Req", "SQL-002")]
    [Trait("Req", "STO-011")]
    [Trait("Req", "STO-014")]
    [Trait("Req", "STO-050")]
    public async Task MovesBesideTwoReapers_FailOnlyAsTheLimitSaysAndEveryTaskEndsOnce()
    {
        const int Rounds = 3;
        const int Instances = 4;
        const int TasksEach = 32;
        await using var db = await CreateAsync(server);
        var failures = new ConcurrentQueue<int>();
        var reaped = new ConcurrentQueue<Guid>();
        var total = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var tasks = new List<Guid>();
            var owners = new List<Guid>();
            for (var i = 0; i < Instances; i++)
            {
                var owner = await db.RegisterAsync();
                owners.Add(owner);
                for (var n = 0; n < TasksEach; n++)
                {
                    await db.EnqueueAsync();
                }

                for (var claimed = 0; claimed < TasksEach;)
                {
                    var claim = await db.ClaimAsync(owner);
                    claimed += claim.Tasks.Count;
                    foreach (var task in claim.Tasks)
                    {
                        tasks.Add(task.TaskId);
                        await db.AskAsync(task.TaskId, owner, Guid.NewGuid());
                        await db.AskAsync(task.TaskId, owner, Guid.NewGuid());
                    }
                }
            }

            foreach (var owner in owners)
            {
                await db.EndInstanceAsync(owner, "expired");
            }

            var moved = 0;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));

            async Task MoverAsync(int part)
            {
                foreach (var task in tasks.Where((_, index) => index % 8 == part))
                {
                    while (true)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        try
                        {
                            if (await db.MoveAsync(task, TaskTerminalStatus.Cancelled) == MoveOutcome.Moved)
                            {
                                Interlocked.Increment(ref moved);
                            }

                            break;
                        }
                        catch (SqlException exception)
                        {
                            // The caller's next attempt.
                            failures.Enqueue(exception.Number);
                        }
                    }
                }
            }

            // Two reapers, as of two instances: each has a leader connection of its own.
            async Task ReaperAsync()
            {
                await using var services = Services(db.Database.App);
                var provider = services.GetRequiredService<ITaskStorageProvider>();
                await using var counting = await Probe.OpenAsync(db.Database.Admin);
                while (await counting.ScalarAsync<int>("SELECT COUNT(*) FROM mcptasks.active_tasks") > 0)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    try
                    {
                        await using var connection =
                            await provider.OpenConnectionAsync(ConnectionPlane.Leader, deadline.Token);
                        var swept = await provider.Dialect.SweepOrphanedTasksAsync(
                            connection, Reap with { BatchSize = 20 }, deadline.Token);
                        Interlocked.Add(ref moved, swept.Total);
                        foreach (var task in swept.Tasks)
                        {
                            reaped.Enqueue(task.TaskId);
                        }
                    }
                    catch (SqlException exception)
                    {
                        // The next tick.
                        failures.Enqueue(exception.Number);
                    }
                }
            }

            var work = Enumerable.Range(0, 8).Select(part => Task.Run(() => MoverAsync(part), Token)).ToList();
            work.Add(Task.Run(ReaperAsync, Token));
            work.Add(Task.Run(ReaperAsync, Token));
            await Task.WhenAll(work);

            total += tasks.Count;
            Assert.Equal(tasks.Count, moved);
            Assert.Equal(total, await db.CountAsync("finished_tasks"));
            Assert.Equal(0, await db.CountAsync("active_tasks"));
            Assert.Equal(0, await db.CountAsync("input_requests"));
            // The reapers return exactly the tasks they moved, a failed call none.
            Assert.Equal(
                (await db.Admin.RowsAsync(
                    "SELECT task_id FROM mcptasks.finished_tasks WHERE terminal_reason = 'instance_dead'"))
                    .Select(Guid.Parse).Order(),
                reaped.Order());
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Failed attempts: {failures.Count} ({string.Join(',', failures.Distinct())})");
        Assert.All(failures, number => Assert.Contains(number, Allowed));
    }

    private static async Task<SweepResult> SweepAsync(ProviderDatabase db)
    {
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        return await db.Dialect.SweepOrphanedTasksAsync(connection, Reap, Token);
    }
}
