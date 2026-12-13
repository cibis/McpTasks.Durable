// Compiled into both provider test projects.
using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Schema;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Schema;
#endif

/// <summary>A whole host, as the application login, against a real database.</summary>
/// <remarks>
/// In the SQL Server project, with <c>MCPTASKS_SERVICEBUS_NAMESPACE</c> set, the hosts run in broker mode
/// with the real Service Bus broker (<c>ServiceBusQueuePairLease</c>).
/// </remarks>
#if SQLSERVER_TESTS
public sealed class HostingStartupTests(TestServer server, ServiceBusQueuePairLease broker)
    : IServerTests, IClassFixture<ServiceBusQueuePairLease>
#else
public sealed class HostingStartupTests(TestServer server) : IServerTests
#endif
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<IHost> BuildServerAsync(string connectionString, Action<DurableTasksOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            EnvironmentName = Environments.Development,
        });
#if SQLSERVER_TESTS
        await broker.RegisterAsync(builder.Services, Token);
#else
        _ = server;
        await Task.CompletedTask;
#endif
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddMcpServer().WithDurableTasks(options =>
        {
            Select(options, connectionString);
            options.UseDataProtection();
            options.TerminationGracePeriodSeconds = 0;
            options.PreStopEndpoint = "mcptasks-t-" + Guid.NewGuid().ToString("N")[..12];
            configure?.Invoke(options);
        });
        return builder.Build();
    }

    [Fact]
    [Trait("Req", "HST-022")]
    public async Task Startup_DatabaseWithoutTheSchema_FailsAskingToMigrate()
    {
        var database = await server.CreateEmptyDatabaseAsync();
#if SQLSERVER_TESTS
        // A second database with the schema, beside the empty one; the one external database has no room for it.
        if (!server.IsExternal)
#endif
        {
            await server.CreateDatabaseAsync();
        }

        using var host = await BuildServerAsync(database.App);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(Token));

        Assert.Contains("migrate", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "HST-022")]
    public async Task Startup_OlderSchema_FailsBeforeTheInstanceRegisters()
    {
        var database = await server.CreateDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        await SetSchemaVersionAsync(admin, 0);
        using var host = await BuildServerAsync(database.App);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(Token));

        Assert.Contains("migrate", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, await admin.ScalarAsync<long>("SELECT count(*) FROM mcptasks.instances"));
    }

    [Theory]
    [Trait("Req", "HST-022")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_ExpectedOrNewerSchema_InsertsTheInstanceRow(bool newer)
    {
        var database = await server.CreateDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        if (newer)
        {
            await SetSchemaVersionAsync(admin, 999);
        }

        using var host = await BuildServerAsync(database.App);

        await host.StartAsync(Token);

        await EventuallyAsync(
            async () => await admin.ScalarAsync<long>(
                "SELECT count(*) FROM mcptasks.instances WHERE state = 'active'") == 1,
            "the instance row");
        await host.StopAsync(Token);
    }

    [Fact]
    [Trait("Req", "HST-022")]
    public async Task Startup_UnreachableDatabase_Fails()
    {
        using var host = await BuildServerAsync(Unreachable);

        await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(Token));
    }

    [Fact]
    [Trait("Req", "HST-032")]
    public async Task Startup_InstanceLabels_AreStoredOnTheInstanceRow()
    {
        var database = await server.CreateDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        using var host = await BuildServerAsync(database.App, options =>
        {
            options.InstanceLabels["pod"] = "pod-7";
            options.InstanceLabels["region"] = "north";
        });

        await host.StartAsync(Token);

        // The row can be seen a moment before the instance knows that it is registered.
        var state = host.Services.GetRequiredService<IInstanceState>();
        await EventuallyAsync(() => Task.FromResult(state.IsActive), "the registration");
        Assert.Equal(1, await admin.ScalarAsync<long>("SELECT count(*) FROM mcptasks.instances"));
        var instance = state.InstanceId;
        var labels = await admin.ScalarAsync<string>(
            $"SELECT labels FROM mcptasks.instances WHERE instance_id = '{instance}'");
        var expected = new JsonObject { ["pod"] = "pod-7", ["region"] = "north" };
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(labels!)), labels);
        await host.StopAsync(Token);
    }
}
