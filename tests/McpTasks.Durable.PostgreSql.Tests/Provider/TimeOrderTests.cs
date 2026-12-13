// Compiled into both provider test projects.
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>
/// The stored times of a task stay in order, <c>created_at</c> = <c>queued_at</c> ≤ <c>claimed_at</c> ≤
/// <c>ended_at</c>, also when a row's times lie after the database's clock (PG-014, SQL-017). Times
/// after the clock stand for a row the statement sees although it committed after the clock was read.
/// </summary>
public sealed class TimeOrderTests(TestServer server) : IServerTests
{
#if SQLSERVER_TESTS
    private const string TimesInOrder = "SQL-017";
#else
    private const string TimesInOrder = "PG-014";
#endif

    private static readonly ReaperMoveRequest Request = new(500, Hour, TimeSpan.FromHours(2));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", TimesInOrder)]
    public async Task Claim_OfATaskQueuedAfterTheClock_StoresItsQueuedTimeAsClaimTime()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        await db.EnqueueAsync();
        await QueuedInAsync(db, 60);

        Assert.Single((await db.ClaimAsync(instance)).Tasks);

        Assert.InRange(await db.SecondsBetweenAsync("active_tasks", "queued_at", "claimed_at"), 0, 0.001);
        Assert.InRange(await db.SecondsFromNowAsync("active_tasks", "claimed_at"), 55, 61);
    }

    [Fact]
    [Trait("Req", TimesInOrder)]
    [Trait("Req", "STO-013")]
    public async Task Move_OfATaskClaimedAfterTheClock_EndsAtItsClaimTimeWithNoRunTime()
    {
        await using var db = await CreateAsync(server);
        var task = await db.ClaimNewAsync(await db.RegisterAsync());
        await db.SetTimeAsync("active_tasks", "claimed_at", 60);

        await db.MoveAsync(task);

        await AssertEndedAsync(db, endedIn: 60, queuedMs: 60_000, runMs: 0);
    }

    [Fact]
    [Trait("Req", TimesInOrder)]
    [Trait("Req", "STO-013")]
    public async Task Move_OfAQueuedTaskQueuedAfterTheClock_EndsAtItsQueuedTime()
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync();
        await QueuedInAsync(db, 60);

        await db.MoveAsync(task, TaskTerminalStatus.Cancelled);

        Assert.Equal(
            ["0|"], await db.Admin.RowsAsync("SELECT queued_ms, run_ms FROM mcptasks.finished_tasks"));
        Assert.InRange(await db.SecondsFromNowAsync("finished_tasks", "ended_at"), 55, 61);
    }

    // A row stored out of order (by an older version): the durations are still never negative.
    [Fact]
    [Trait("Req", TimesInOrder)]
#if SQLSERVER_TESTS
    [Trait("Req", "SQL-002")]
#endif
    [Trait("Req", "STO-013")]
    public async Task Move_OfARowClaimedBeforeItWasQueued_EndsAtTheLatestTimeWithNoNegativeDuration()
    {
        await using var db = await CreateAsync(server);
        var task = await db.ClaimNewAsync(await db.RegisterAsync());
        await QueuedInAsync(db, 120);
        await db.SetTimeAsync("active_tasks", "claimed_at", 60);

        await db.MoveAsync(task);

        // ended_at = queued_at, the latest; neither duration is negative.
        Assert.InRange(await db.SecondsFromNowAsync("finished_tasks", "ended_at"), 115, 121);
        Assert.Equal(0, await db.Admin.ScalarAsync<long>("SELECT queued_ms FROM mcptasks.finished_tasks"));
        Assert.True(await db.Admin.ScalarAsync<long>("SELECT run_ms FROM mcptasks.finished_tasks") >= 0);
    }

    [Fact]
    [Trait("Req", TimesInOrder)]
    [Trait("Req", "STO-050")]
    public async Task Sweep_OfATaskClaimedAfterTheClock_StoresAndReturnsItsClaimTimeAsEnd()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        await db.ClaimNewAsync(instance);
        await db.SetTimeAsync("active_tasks", "claimed_at", 60);
        await db.EndInstanceAsync(instance, "expired");

        SweepResult swept;
        await using (var connection = await db.OpenAsync(ConnectionPlane.Leader))
        {
            swept = await db.Dialect.SweepOrphanedTasksAsync(connection, Request, Token);
        }

        await AssertEndedAsync(db, endedIn: 60, queuedMs: 60_000, runMs: 0);
        await AssertReturnedAsync(db, Assert.Single(swept.Tasks));
    }

    [Fact]
    [Trait("Req", TimesInOrder)]
    [Trait("Req", "STO-050")]
    public async Task Expire_OfATaskClaimedAfterTheClock_StoresAndReturnsItsClaimTimeAsEnd()
    {
        await using var db = await CreateAsync(server);
        await db.ClaimNewAsync(await db.RegisterAsync());
        await db.SetTimeAsync("active_tasks", "claimed_at", 60);
        await db.SetTimeAsync("active_tasks", "expires_at", -1);

        IReadOnlyList<ReapedTask> expired;
        await using (var connection = await db.OpenAsync(ConnectionPlane.Leader))
        {
            expired = await db.Dialect.ExpireTasksAsync(connection, Request, Token);
        }

        await AssertEndedAsync(db, endedIn: 60, queuedMs: 60_000, runMs: 0);
        await AssertReturnedAsync(db, Assert.Single(expired));
    }

    /// <summary>Sets <c>created_at</c> and <c>queued_at</c> of every active row to the same time.</summary>
    private static async Task QueuedInAsync(ProviderDatabase db, int seconds)
    {
        await db.SetTimeAsync("active_tasks", "queued_at", seconds);
        await db.Admin.ExecuteAsync("UPDATE mcptasks.active_tasks SET created_at = queued_at");
    }

    /// <summary>
    /// The one finished row: ended this many seconds after the clock, with these durations (± 1 s where
    /// the arrangement set two times with two reads of the clock).
    /// </summary>
    private static async Task AssertEndedAsync(ProviderDatabase db, int endedIn, long queuedMs, long runMs)
    {
        Assert.InRange(await db.SecondsFromNowAsync("finished_tasks", "ended_at"), endedIn - 5, endedIn + 1);
        Assert.InRange(
            await db.Admin.ScalarAsync<long>("SELECT queued_ms FROM mcptasks.finished_tasks"),
            Math.Max(0, queuedMs - 1_000),
            queuedMs + 1_000);
        Assert.InRange(
            await db.Admin.ScalarAsync<long>("SELECT run_ms FROM mcptasks.finished_tasks"),
            Math.Max(0, runMs - 1_000),
            runMs + 1_000);
        Assert.True(await db.SecondsBetweenAsync("finished_tasks", "created_at", "ended_at") >= 0);
    }

    /// <summary>The returned task carries the stored end and durations.</summary>
    private static async Task AssertReturnedAsync(ProviderDatabase db, ReapedTask task)
    {
        var stored = await db.NowAsync()
            + TimeSpan.FromSeconds(await db.SecondsFromNowAsync("finished_tasks", "ended_at"));
        Assert.InRange(
            (task.Ended.EndedAt.UtcDateTime - stored).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.Zero, task.Ended.RunDuration);
        Assert.InRange(task.Ended.QueuedDuration, TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(61));
    }
}
