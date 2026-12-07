using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.PostgreSql.Tests.Provider;

/// <summary>The lifetime a TTL move adds, in a session whose time zone has daylight saving time.</summary>
public sealed class TtlTimeZoneTests(PostgreSqlServer server) : IServerTests
{
    private const string Zone = "Europe/Berlin";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "PG-012")]
    [Trait("Req", "STO-013")]
    public async Task Expire_WithATtlAcrossADaylightSavingChange_AddsExactElapsedTime()
    {
        await using var db = await CreateAsync(server);
        // Before the application opens its first connection, so that every session gets it.
        await db.Admin.ExecuteAsync($"ALTER DATABASE \"{db.Database.Name}\" SET timezone TO '{Zone}'");
        await using var connection = await db.OpenAsync(ConnectionPlane.Leader);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SHOW timezone";
            Assert.Equal(Zone, (string?)await command.ExecuteScalarAsync(Token));
        }

        // A number of days that leads from now into the other offset.
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Zone);
        var now = DateTime.SpecifyKind(await db.NowAsync(), DateTimeKind.Utc);
        var days = Enumerable.Range(1, 365).First(candidate =>
            zone.GetUtcOffset(now.AddDays(candidate)) != zone.GetUtcOffset(now));
        days += 10;
        Assert.NotEqual(zone.GetUtcOffset(now), zone.GetUtcOffset(now.AddDays(days)));
        var seconds = days * 86_400;
        var task = await db.EnqueueAsync(ttl: TimeSpan.FromSeconds(seconds));
        await db.SetTimeAsync("active_tasks", "created_at", -(seconds + 60));
        await db.SetTimeAsync("active_tasks", "expires_at", -60);
        var ttl = await db.SecondsBetweenAsync("active_tasks", "created_at", "expires_at");
        var longer = TimeSpan.FromDays(1000);

        var moved = await db.Dialect.ExpireTasksAsync(
            connection, new ReaperMoveRequest(500, longer, longer), Token);

        Assert.Equal(task, Assert.Single(moved).TaskId);
        Assert.InRange(ttl, seconds - 1, seconds + 30);
        Assert.Equal(
            ttl, await db.SecondsBetweenAsync("finished_tasks", "ended_at", "result_expires_at"), 0.001);
    }
}
