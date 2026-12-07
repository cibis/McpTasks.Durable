using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.PostgreSql.Tests.Provider;

/// <summary>
/// Stored times computed from a duration, on a database whose time zone has daylight saving time:
/// each is that exact elapsed time, also across a clock change (PG-012).
/// </summary>
public sealed class DurationTimeZoneTests(PostgreSqlServer server) : IServerTests
{
    private const string Zone = "Europe/Vilnius";

    private const double Exact = 0.000_5;

    private static readonly TimeSpan Short = TimeSpan.FromHours(1);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "PG-012")]
    public async Task Enqueue_WithATtlAcrossAClockChange_ExpiresExactlyThatLaterThanCreated()
    {
        await using var db = await CreateInZoneAsync();
        var ttl = await AcrossAClockChangeAsync(db);

        await db.EnqueueAsync(ttl: ttl);

        Assert.Equal(
            ttl.TotalSeconds,
            await db.SecondsBetweenAsync("active_tasks", "created_at", "expires_at"),
            Exact);
    }

    [Theory]
    [Trait("Req", "PG-012")]
    [Trait("Req", "STO-013")]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Move_AcrossAClockChange_DeletesExactlyTheLargerDurationLater(bool owner, bool ttlIsLarger)
    {
        await using var db = await CreateInZoneAsync();
        var across = await AcrossAClockChangeAsync(db);
        var instance = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(instance);

        var outcome = await db.MoveAsync(
            task,
            owner: owner ? instance : null,
            ttl: ttlIsLarger ? across : Short,
            retention: ttlIsLarger ? Short : across);

        Assert.Equal(MoveOutcome.Moved, outcome);
        Assert.Equal(across.TotalSeconds, await EndedToDeleteAsync(db), Exact);
    }

    [Theory]
    [Trait("Req", "PG-012")]
    [Trait("Req", "STO-013")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sweep_AcrossAClockChange_DeletesExactlyTheLargerDurationLater(bool ttlIsLarger)
    {
        await using var db = await CreateInZoneAsync();
        var across = await AcrossAClockChangeAsync(db);
        var instance = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(instance);
        await db.EndInstanceAsync(instance, "expired");
        await using var connection = await OpenInZoneAsync(db, ConnectionPlane.Leader);

        var swept = await db.Dialect.SweepOrphanedTasksAsync(
            connection,
            new ReaperMoveRequest(500, ttlIsLarger ? across : Short, ttlIsLarger ? Short : across),
            Token);

        Assert.Equal(task, Assert.Single(swept.Tasks).TaskId);
        Assert.Equal(across.TotalSeconds, await EndedToDeleteAsync(db), Exact);
    }

    [Theory]
    [Trait("Req", "PG-012")]
    [Trait("Req", "STO-013")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expire_AcrossAClockChange_KeepsBothDurationsExact(bool ttlIsLarger)
    {
        await using var db = await CreateInZoneAsync();
        var across = await AcrossAClockChangeAsync(db);
        // With the retention as the larger one, the task's own TTL crosses the change too.
        var taskTtl = ttlIsLarger ? across : across - TimeSpan.FromDays(1);
        var seconds = (long)taskTtl.TotalSeconds;
        await db.EnqueueAsync(ttl: taskTtl);
        await MakeExpiredAsync(db, seconds);
        var rowTtl = await db.SecondsBetweenAsync("active_tasks", "created_at", "expires_at");
        await using var connection = await OpenInZoneAsync(db, ConnectionPlane.Leader);

        var moved = await db.Dialect.ExpireTasksAsync(
            connection,
            new ReaperMoveRequest(500, ttlIsLarger ? across : Short, ttlIsLarger ? Short : across),
            Token);

        Assert.Single(moved);
        var deleted = await EndedToDeleteAsync(db);
        var readable = await db.SecondsBetweenAsync("finished_tasks", "ended_at", "result_expires_at");
        Assert.Equal(across.TotalSeconds, deleted, Exact);
        Assert.Equal(rowTtl, readable, Exact);
        Assert.True(readable <= deleted, $"{readable} > {deleted}");
    }

    [Fact]
    [Trait("Req", "PG-012")]
    [Trait("Req", "STO-013")]
    public async Task Expire_WithARowTtlPastTheDeletion_IsReadableExactlyUntilTheDeletion()
    {
        await using var db = await CreateInZoneAsync();
        var across = await AcrossAClockChangeAsync(db);
        var seconds = (long)(across + TimeSpan.FromDays(5)).TotalSeconds;
        await db.EnqueueAsync(ttl: TimeSpan.FromSeconds(seconds));
        await MakeExpiredAsync(db, seconds);
        await using var connection = await OpenInZoneAsync(db, ConnectionPlane.Leader);

        var moved = await db.Dialect.ExpireTasksAsync(
            connection, new ReaperMoveRequest(500, across, Short), Token);

        Assert.Single(moved);
        Assert.Equal(across.TotalSeconds, await EndedToDeleteAsync(db), Exact);
        Assert.Equal(
            across.TotalSeconds,
            await db.SecondsBetweenAsync("finished_tasks", "ended_at", "result_expires_at"),
            Exact);
    }

    [Fact]
    [Trait("Req", "PG-012")]
    public async Task Heartbeat_WithALeaseAcrossAClockChange_ExpiresExactlyThatAfterTheDatabasesNow()
    {
        await using var db = await CreateInZoneAsync();
        var lease = await AcrossAClockChangeAsync(db);
        var instance = await db.RegisterAsync();
        await using var connection = await OpenInZoneAsync(db, ConnectionPlane.Heartbeat);
        await using var transaction = await connection.BeginTransactionAsync(Token);

        Assert.Equal(1, db.Provider.Heartbeat(connection, transaction, instance, lease, 0));

        // now() is the start of this transaction for both statements.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT extract(epoch FROM lease_expires_at - now())::float8 FROM mcptasks.instances " +
            $"WHERE instance_id = '{instance}'";
        var seconds = (double)(await command.ExecuteScalarAsync(Token))!;
        await transaction.RollbackAsync(Token);
        Assert.Equal(lease.TotalSeconds, seconds, Exact);
    }

    /// <summary>A database whose sessions, opened from now on, are in the zone.</summary>
    private async Task<ProviderDatabase> CreateInZoneAsync()
    {
        var db = await CreateAsync(server);
        // Before the application opens its first connection, so that every session gets it.
        await db.Admin.ExecuteAsync($"ALTER DATABASE \"{db.Database.Name}\" SET timezone TO '{Zone}'");
        await using var connection = await OpenInZoneAsync(db, ConnectionPlane.Data);
        return db;
    }

    private static async Task<DbConnection> OpenInZoneAsync(ProviderDatabase db, ConnectionPlane plane)
    {
        var connection = await db.OpenAsync(plane);
        await using var command = connection.CreateCommand();
        command.CommandText = "SHOW timezone";
        Assert.Equal(Zone, (string?)await command.ExecuteScalarAsync(Token));
        return connection;
    }

    /// <summary>Whole days that lead from the database's now into the zone's other offset.</summary>
    private static async Task<TimeSpan> AcrossAClockChangeAsync(ProviderDatabase db)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Zone);
        var now = DateTime.SpecifyKind(await db.NowAsync(), DateTimeKind.Utc);
        var first = Enumerable.Range(1, 365).First(days =>
            zone.GetUtcOffset(now.AddDays(days)) != zone.GetUtcOffset(now));
        var across = TimeSpan.FromDays(first + 10);
        Assert.NotEqual(zone.GetUtcOffset(now), zone.GetUtcOffset(now + across));
        Assert.NotEqual(
            zone.GetUtcOffset(now), zone.GetUtcOffset(now + across - TimeSpan.FromDays(1)));
        return across;
    }

    /// <summary>
    /// The only task expired a minute ago and its TTL is exactly this many seconds. One statement, so
    /// that both times start from the same now.
    /// </summary>
    private static Task<int> MakeExpiredAsync(ProviderDatabase db, long ttlSeconds) =>
        db.Admin.ExecuteAsync(
            "UPDATE mcptasks.active_tasks SET " +
            $"created_at = now() - make_interval(secs => {ttlSeconds + 60}), " +
            "expires_at = now() - make_interval(secs => 60)");

    private static Task<double> EndedToDeleteAsync(ProviderDatabase db) =>
        db.SecondsBetweenAsync("finished_tasks", "ended_at", "delete_after");
}
