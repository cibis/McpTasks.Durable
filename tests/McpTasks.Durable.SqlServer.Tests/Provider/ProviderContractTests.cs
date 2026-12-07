using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Provider;

/// <summary>The provider's creation, schema calls, startup checks and clock.</summary>
public sealed class ProviderContractTests(SqlServerServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SQL-012")]
    public async Task Provider_ForAnUnreachableDatabase_IsStillCreated()
    {
        await using var services = Services(Unreachable);

        var provider = Provider(services);

        Assert.NotNull(provider.Dialect);
        Assert.NotEmpty(provider.Name);
        Assert.True(provider.ExpectedSchemaVersion >= 1);
    }

    [Fact]
    [Trait("Req", "STO-036")]
    [Trait("Req", "STO-037")]
    [Trait("Req", "STO-006")]
    [Trait("Req", "SQL-011")]
    public async Task ApplySchema_OnAnEmptyDatabase_BringsItToTheExpectedVersion()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        // The options already on, so that applying does not need the database to itself.
        await server.TurnOptionsOnAsync(database);
        await using var services = Services(database.Admin);
        var provider = Provider(services);

        var before = await provider.GetSchemaVersionAsync(Token);
        await provider.ApplySchemaAsync(Token);
        await provider.ApplySchemaAsync(Token);

        Assert.Null(before);
        Assert.Equal(provider.ExpectedSchemaVersion, await provider.GetSchemaVersionAsync(Token));
    }

    [Fact]
    [Trait("Req", "STO-036")]
    [Trait("Req", "STO-037")]
    public async Task SchemaCalls_AgainstAnUnreachableDatabase_Throw()
    {
        await using var services = Services(Unreachable);
        var provider = Provider(services);

        await Assert.ThrowsAnyAsync<Exception>(() => provider.ApplySchemaAsync(Token));
        await Assert.ThrowsAnyAsync<Exception>(() => provider.GetSchemaVersionAsync(Token));
    }

    [Fact]
    [Trait("Req", "STO-037")]
    [Trait("Req", "STO-007")]
    [Trait("Req", "STO-033")]
    public async Task SchemaVersion_NewerThanExpected_IsReportedUnderTheApplicationLoginWithoutFindings()
    {
        var database = await server.CreateDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        await SetSchemaVersionAsync(admin, 999);
        await using var services = Services(database.App);
        var provider = Provider(services);

        Assert.Equal(999, await provider.GetSchemaVersionAsync(Token));
        Assert.Empty(await provider.RunStartupChecksAsync(Token));
    }

    [Theory]
    [Trait("Req", "STO-033")]
    [Trait("Req", "STO-037")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupChecks_WithOrWithoutTheSchema_FindNothing(bool migrated)
    {
        var database = migrated
            ? await server.CreateDatabaseAsync()
            : await server.CreateEmptyDatabaseAsync();
        if (!migrated)
        {
            // The database options are not objects of the schema: set as a migrated database has them.
            await server.TurnOptionsOnAsync(database);
        }

        await using var asApplication = Services(database.App);
        await using var asAdministrator = Services(database.Admin);

        Assert.Empty(await Provider(asApplication).RunStartupChecksAsync(Token));
        Assert.Empty(await Provider(asAdministrator).RunStartupChecksAsync(Token));
    }

    [Fact]
    [Trait("Req", "SQL-005")]
    [Trait("Req", "STO-044")]
    public async Task DatabaseClockExpression_IsSysUtcDateTime()
    {
        await using var services = Services(Unreachable);

        Assert.Equal("SYSUTCDATETIME()", Provider(services).UtcNowSql, ignoreCase: true);
    }

    private static ITaskStorageProvider Provider(ServiceProvider services) =>
        services.GetRequiredService<ITaskStorageProvider>();
}
