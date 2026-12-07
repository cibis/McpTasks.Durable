using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.PostgreSql.Tests.Schema;

/// <summary>A server of the oldest supported major version.</summary>
public sealed class OldestSupportedServer : PostgreSqlServer
{
    protected override string Image => "postgres:14";
}

public sealed class OldestSupportedVersionTests(OldestSupportedServer server)
    : IClassFixture<OldestSupportedServer>
{
    [Fact]
    [Trait("Req", "PG-001")]
    public async Task Migrate_OnPostgreSql14_AppliesTheSchema()
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = await Probe.OpenAsync(database.App);

        Assert.StartsWith("14.", app.PostgreSqlVersion.ToString(), StringComparison.Ordinal);
        Assert.True(await app.ScalarAsync<int>("SELECT mcptasks.schema_version()::int") >= 1);
    }
}

public sealed class RegistrationTests
{
    [Fact]
    [Trait("Req", "PG-010")]
    [Trait("Req", "HST-004")]
    public void UsePostgreSql_OnTheOptions_ReturnsThemWithoutNeedingADatabase()
    {
        var options = new DurableTasksOptions();

        Assert.Same(options, options.UsePostgreSql("Host=nowhere.invalid"));
        Assert.Same(options, options.UsePostgreSql("Host=nowhere.invalid", "Host=direct.invalid"));
    }
}
