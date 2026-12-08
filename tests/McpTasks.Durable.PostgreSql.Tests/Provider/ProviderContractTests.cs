using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace McpTasks.Durable.PostgreSql.Tests.Provider;

/// <summary>Schema delivery, startup checks, diagnostics and the database clock.</summary>
public sealed class ProviderContractTests(PostgreSqlServer server) : IClassFixture<PostgreSqlServer>
{
    private const string Unreachable =
        "Host=127.0.0.1;Port=1;Username=nobody;Password=nothing;Database=none;Timeout=2";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "PG-010")]
    public async Task Provider_ForAnUnreachableDatabase_IsStillCreated()
    {
        await using var services = ProviderDatabase.Services(Unreachable);

        var provider = Provider(services);

        Assert.NotNull(provider.Dialect);
        Assert.NotEmpty(provider.Name);
        Assert.True(provider.ExpectedSchemaVersion >= 1);
    }

    [Fact]
    [Trait("Req", "STO-036")]
    [Trait("Req", "STO-037")]
    [Trait("Req", "STO-006")]
    [Trait("Req", "PG-009")]
    public async Task ApplySchema_OnAnEmptyDatabase_BringsItToTheExpectedVersion()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        await using var services = ProviderDatabase.Services(database.Admin);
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
        await using var services = ProviderDatabase.Services(Unreachable);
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
        await admin.ExecuteAsync(
            "CREATE OR REPLACE FUNCTION mcptasks.schema_version() RETURNS integer " +
            "LANGUAGE sql STABLE AS 'SELECT 999'");
        await using var services = ProviderDatabase.Services(database.App);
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
        await using var services = ProviderDatabase.Services(database.Admin);

        Assert.Empty(await Provider(services).RunStartupChecksAsync(Token));
    }

    [Theory]
    [Trait("Req", "STO-044")]
    [Trait("Req", "STO-016")]
    [InlineData("Pacific/Kiritimati")]
    [InlineData("Etc/GMT+12")]
    public async Task DatabaseClock_InAnySessionTimeZone_ComparesWithTheStoredTimes(string zone)
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        await using var services = ProviderDatabase.Services($"{db.Database.App};Timezone={zone}");
        var provider = Provider(services);
        var task = StorageIds.NewTaskId();
        await using var connection = await provider.OpenConnectionAsync(ConnectionPlane.Data, Token);
        await provider.Dialect.EnqueueAsync(
            connection,
            new NewTask(task, "i", "s", "t", "1", new byte[] { 1 }, ProviderDatabase.Hour),
            Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT extract(epoch FROM (expires_at - ({provider.UtcNowSql})))::float8 FROM mcptasks.active_tasks";

        var secondsLeft = (double)(await command.ExecuteScalarAsync(Token))!;

        Assert.InRange(secondsLeft, 3580, 3605);
        Assert.NotNull(await provider.Dialect.ReadAsync(connection, task, "i", "s", Token));
        // The same instant as seen from a session in UTC.
        Assert.True(await db.Admin.ScalarAsync<bool>(
            "SELECT expires_at - now() BETWEEN interval '3580 seconds' AND interval '3605 seconds' " +
            "FROM mcptasks.active_tasks"));
    }

    [Fact]
    [Trait("Req", "PG-008")]
    [Trait("Req", "STO-033")]
    public async Task Diagnostics_AfterRowsDie_ReportTheDeadRowsOfActiveTasks()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        // Fewer than the autovacuum threshold, so nothing cleans them up during the test.
        for (var i = 0; i < 50; i++)
        {
            await db.MoveAsync(await db.EnqueueAsync());
        }

        NpgsqlConnection.ClearAllPools();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        long debt;
        do
        {
            debt = (await db.Provider.GetDiagnosticsAsync(deadline.Token)).CleanupDebt;
            if (debt < 50)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
            }
        }
        while (debt < 50);

        Assert.InRange(debt, 50, 100);
    }

    [Fact]
    [Trait("Req", "PG-008")]
    public async Task Diagnostics_WithoutAnotherOpenTransaction_ReportNoAge()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);

        Assert.Null((await db.Provider.GetDiagnosticsAsync(Token)).OldestTransactionAge);
    }

    [Fact]
    [Trait("Req", "PG-008")]
    public async Task Diagnostics_WithAnotherRolesOpenTransaction_ReportItsAge()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        await using var other = await Probe.OpenAsync(db.Database.Admin);
        await using var open = await other.BeginTransactionAsync(Token);
        await other.ExecuteAsync("SELECT txid_current()");
        await db.Admin.WaitUntilAsync(
            "SELECT now() - xact_start > interval '1 second' FROM pg_stat_activity WHERE pid = $1",
            other.ProcessID);

        var age = (await db.Provider.GetDiagnosticsAsync(Token)).OldestTransactionAge;

        Assert.NotNull(age);
        Assert.InRange(age.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
    }

    [Fact]
    [Trait("Req", "PG-008")]
    public async Task Diagnostics_WithAPreparedTransaction_ReportItsAge()
    {
        await using var db = await ProviderDatabase.CreateAsync(server);
        await db.Admin.ExecuteAsync("BEGIN");
        await db.Admin.ExecuteAsync("SELECT txid_current()");
        await db.Admin.ExecuteAsync($"PREPARE TRANSACTION '{db.Database.Name}'");
        try
        {
            Assert.NotNull((await db.Provider.GetDiagnosticsAsync(Token)).OldestTransactionAge);
        }
        finally
        {
            await db.Admin.ExecuteAsync($"ROLLBACK PREPARED '{db.Database.Name}'");
        }
    }

    private static ITaskStorageProvider Provider(ServiceProvider services) =>
        services.GetRequiredService<ITaskStorageProvider>();
}
