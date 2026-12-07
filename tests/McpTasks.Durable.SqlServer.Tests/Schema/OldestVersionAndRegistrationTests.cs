using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.SqlServer.Tests.Schema;

/// <summary>A server of the oldest supported version.</summary>
public sealed class OldestSupportedServer : SqlServerServer
{
    protected override string? External => null;

    protected override string Image => "mcr.microsoft.com/mssql/server:2019-latest";
}

/// <summary>Own server: its own SQL Server 2019 container.</summary>
[Trait("Server", "Own")]
public sealed class OldestSupportedVersionTests(OldestSupportedServer oldest)
    : IClassFixture<OldestSupportedServer>
{
    [Fact]
    [Trait("Req", "SQL-001")]
    public async Task Migrate_OnSqlServer2019_AppliesTheSchemaAndATaskRunsThroughIt()
    {
        await using var db = await CreateAsync(oldest);
        Assert.Equal(
            "15",
            await db.Admin.ScalarAsync<string>(
                "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS nvarchar(10))"));

        var task = await db.ClaimNewAsync(await db.RegisterAsync());

        Assert.Equal(MoveOutcome.Moved, await db.MoveAsync(task, result: [1]));
        Assert.IsType<FinishedTaskSnapshot>(await db.ReadAsync(task));
        Assert.Empty(await db.Provider.RunStartupChecksAsync(TestContext.Current.CancellationToken));
    }
}

public sealed class RegistrationTests(SqlServerServer server) : IServerTests
{
    [Fact]
    [Trait("Req", "SQL-012")]
    [Trait("Req", "HST-004")]
    public void UseSqlServer_OnTheOptions_ReturnsThemWithoutNeedingADatabase()
    {
        var options = new DurableTasksOptions();

        Assert.Same(options, options.UseSqlServer("Server=nowhere.invalid"));
        Assert.Same(options, options.UseSqlServer("Server=elsewhere.invalid"));
    }

    [Fact]
    [Trait("Req", "SQL-012")]
    [Trait("Req", "HST-004")]
    public async Task UseSqlServer_CalledTwice_ConnectsWithTheLastCall()
    {
        var database = await server.CreateDatabaseAsync();
        var options = new DurableTasksOptions();
        options.UseSqlServer("Server=nowhere.invalid;Connect Timeout=2");
        options.UseSqlServer(database.App + ";Application Name=last");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(provider => options.StorageProviderFactory!(provider));
        await using var built = services.BuildServiceProvider();
        var token = TestContext.Current.CancellationToken;

        await using var connection = await built.GetRequiredService<ITaskStorageProvider>()
            .OpenConnectionAsync(ConnectionPlane.Data, token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT APP_NAME()";

        Assert.Equal("last", await command.ExecuteScalarAsync(token));
    }
}
