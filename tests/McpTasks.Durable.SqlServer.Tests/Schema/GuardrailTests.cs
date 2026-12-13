using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace McpTasks.Durable.SqlServer.Tests.Schema;

/// <summary>The startup checks of SQL-003 and SQL-004, under the application's login.</summary>
/// <remarks>The hosts run in broker mode with <c>MCPTASKS_SERVICEBUS_NAMESPACE</c> set (<see cref="ServiceBusQueuePairLease"/>).</remarks>
public sealed class GuardrailTests(SqlServerServer server, ServiceBusQueuePairLease broker)
    : IServerTests, IClassFixture<ServiceBusQueuePairLease>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SQL-003")]
    [Trait("Server", "Own")]
    public async Task StartupChecks_WithReadCommittedSnapshotOff_ReportAnError()
    {
        var database = await server.CreateDatabaseAsync();
        await TurnOffAsync(database, "READ_COMMITTED_SNAPSHOT");

        var findings = await ChecksAsync(database);

        Assert.Contains(findings, finding => finding.Severity == StartupCheckSeverity.Error);
    }

    [Fact]
    [Trait("Req", "SQL-003")]
    [Trait("Server", "Own")]
    public async Task StartupChecks_WithAcceleratedDatabaseRecoveryOff_ReportOnlyAWarning()
    {
        var database = await server.CreateDatabaseAsync();
        await TurnOffAsync(database, "ACCELERATED_DATABASE_RECOVERY =");

        var findings = await ChecksAsync(database);

        Assert.Equal(StartupCheckSeverity.Warning, Assert.Single(findings).Severity);
    }

    [Theory]
    [Trait("Req", "SQL-004")]
    [InlineData("own-foreign-key")]
    [InlineData("referencing-foreign-key-visible")]
    [InlineData("referencing-foreign-key-hidden")]
    [InlineData("trigger")]
    [InlineData("disabled-trigger")]
    [InlineData("check-constraint")]
    public async Task StartupChecks_WithAConstraintOrTriggerOnFinishedTasks_ReportAnError(string what)
    {
        var database = await server.CreateDatabaseAsync();
        await BreakAsync(database, what);

        var findings = await ChecksAsync(database);

        Assert.Contains(findings, finding => finding.Severity == StartupCheckSeverity.Error);
    }

    [Fact]
    [Trait("Req", "SQL-003")]
    [Trait("Req", "HST-023")]
    [Trait("Server", "Own")]
    public async Task Startup_WithReadCommittedSnapshotOff_FailsBeforeTheInstanceRegisters()
    {
        var database = await server.CreateDatabaseAsync();
        await TurnOffAsync(database, "READ_COMMITTED_SNAPSHOT");

        await AssertStartupFailsAsync(database);
    }

    [Fact]
    [Trait("Req", "SQL-003")]
    [Trait("Req", "HST-023")]
    public async Task Startup_WithACheckConstraintOnFinishedTasks_FailsBeforeTheInstanceRegisters()
    {
        var database = await server.CreateDatabaseAsync();
        await BreakAsync(database, "check-constraint");

        await AssertStartupFailsAsync(database);
    }

    private async Task AssertStartupFailsAsync(TestDatabase database)
    {
        var messages = (await ChecksAsync(database))
            .Where(finding => finding.Severity == StartupCheckSeverity.Error)
            .Select(finding => finding.Message)
            .ToList();
        using var host = await BuildServerAsync(database.App);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(Token));

        Assert.NotEmpty(messages);
        Assert.All(messages, message => Assert.Contains(message, exception.Message, StringComparison.Ordinal));
        await using var admin = await Probe.OpenAsync(database.Admin);
        Assert.Equal(0, await admin.ScalarAsync<int>("SELECT COUNT(*) FROM mcptasks.instances"));
    }

    [Fact]
    [Trait("Req", "SQL-003")]
    [Trait("Req", "HST-023")]
    [Trait("Server", "Own")]
    public async Task Startup_WithOnlyAWarning_Starts()
    {
        var database = await server.CreateDatabaseAsync();
        await TurnOffAsync(database, "ACCELERATED_DATABASE_RECOVERY =");
        using var host = await BuildServerAsync(database.App);

        await host.StartAsync(Token);

        await host.StopAsync(Token);
    }

    private async Task<IHost> BuildServerAsync(string connectionString)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            EnvironmentName = Environments.Development,
        });
        await broker.RegisterAsync(builder.Services, Token);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddMcpServer().WithDurableTasks(options =>
        {
            options.UseSqlServer(connectionString);
            options.UseDataProtection();
            options.TerminationGracePeriodSeconds = 0;
            options.PreStopEndpoint = "mcptasks-g-" + Guid.NewGuid().ToString("N")[..12];
        });
        return builder.Build();
    }

    private Task TurnOffAsync(TestDatabase database, string option) =>
        server.ExecuteAloneAsync(
            "master", $"ALTER DATABASE {database.Name} SET {option} OFF WITH ROLLBACK IMMEDIATE");

    private async Task BreakAsync(TestDatabase database, string what)
    {
        string[] statements = what switch
        {
            "own-foreign-key" =>
            [
                "CREATE TABLE dbo.other (id uniqueidentifier NOT NULL PRIMARY KEY)",
                "ALTER TABLE mcptasks.finished_tasks ADD CONSTRAINT fk_own FOREIGN KEY (instance_id) " +
                "REFERENCES dbo.other (id)",
            ],
            "referencing-foreign-key-visible" =>
            [
                "CREATE TABLE dbo.other (id uniqueidentifier NOT NULL " +
                "REFERENCES mcptasks.finished_tasks (task_id))",
                $"GRANT SELECT ON dbo.other TO {SqlServerServer.AppLogin}",
            ],
            // The application login has no permission on the table, so it does not see it.
            "referencing-foreign-key-hidden" =>
            [
                "CREATE TABLE dbo.other (id uniqueidentifier NOT NULL " +
                "REFERENCES mcptasks.finished_tasks (task_id))",
            ],
            "trigger" =>
            [
                "CREATE TRIGGER mcptasks.extra ON mcptasks.finished_tasks AFTER INSERT AS BEGIN SET NOCOUNT ON; END",
            ],
            "disabled-trigger" =>
            [
                "CREATE TRIGGER mcptasks.extra ON mcptasks.finished_tasks AFTER INSERT AS BEGIN SET NOCOUNT ON; END",
                "DISABLE TRIGGER mcptasks.extra ON mcptasks.finished_tasks",
            ],
            "check-constraint" =>
            [
                "ALTER TABLE mcptasks.finished_tasks ADD CONSTRAINT ck_extra CHECK (queued_ms >= 0)",
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
        foreach (var statement in statements)
        {
            await server.ExecuteAloneAsync(database.Name, statement);
        }
    }

    private static async Task<IReadOnlyList<StartupCheckFinding>> ChecksAsync(TestDatabase database)
    {
        await using var services = Services(database.App);
        return await services.GetRequiredService<ITaskStorageProvider>().RunStartupChecksAsync(Token);
    }
}
