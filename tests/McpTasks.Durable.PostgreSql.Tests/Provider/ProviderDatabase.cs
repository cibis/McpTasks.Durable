// Compiled into both provider test projects. The provider's own part (administrator's connection,
// arranging and observing in its SQL) is in that project's Database folder.
using System.Data.Common;
using System.Diagnostics;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.Provider;
#else
namespace McpTasks.Durable.PostgreSql.Tests.Provider;
#endif

/// <summary>
/// The provider and the shared statements over one test database, logged in as the application, plus
/// an administrator's connection to arrange rows and to look at them.
/// </summary>
internal sealed partial class ProviderDatabase : IAsyncDisposable
{
    public const string Issuer = "https://issuer.test";
    public const string Alice = "alice";
    public const string Bob = "bob";
    public const string Tool = "tool-a";

    public static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);

    private readonly ServiceProvider _services;

    public TestDatabase Database { get; }

    public ITaskStorageProvider Provider => _services.GetRequiredService<ITaskStorageProvider>();

    public ITaskDialect Dialect => Provider.Dialect;

    public ITaskStatements Statements => _services.GetRequiredService<ITaskStatements>();

    public IControlStatements Control => _services.GetRequiredService<IControlStatements>();

    public ITaskReader Reader => _services.GetRequiredService<ITaskReader>();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The services of a provider selected with these connection strings and options.</summary>
    public static ServiceProvider Services(
        string connectionString,
        string? controlConnectionString = null,
        Action<DurableTasksOptions>? configure = null)
    {
        var options = new DurableTasksOptions();
        configure?.Invoke(options);
        Select(options, connectionString, controlConnectionString);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(provider => options.StorageProviderFactory!(provider));
        services.AddMcpTasksTelemetry();
        services.AddMcpTasksStorage();
        return services.BuildServiceProvider();
    }

    /// <summary>Waits, with a deadline, until the condition holds.</summary>
    public static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(20))
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        }
    }

    public ValueTask<DbConnection> OpenAsync(ConnectionPlane plane = ConnectionPlane.Data) =>
        Provider.OpenConnectionAsync(plane, Token);

    public async Task<Guid> EnqueueAsync(
        string subject = Alice, string tool = Tool, TimeSpan? ttl = null, string issuer = Issuer)
    {
        var id = StorageIds.NewTaskId();
        await using var connection = await OpenAsync();
        await Dialect.EnqueueAsync(
            connection,
            new NewTask(id, issuer, subject, tool, "1", new byte[] { 1, 2, 3 }, ttl ?? Hour),
            Token);
        return id;
    }

    public async Task<Guid> RegisterAsync(Guid? instanceId = null)
    {
        var id = instanceId ?? StorageIds.NewInstanceId();
        // Arranging is not under test: it runs under long statement limits of its own, as the first
        // statement on a loaded Azure SQL database took longer than the default (run 49186681571).
        await using var arranging = Services(
            Database.App,
            configure: options =>
            {
                options.DataStatementTimeout = TimeSpan.FromSeconds(30);
                options.ControlStatementTimeout = TimeSpan.FromSeconds(30);
            });
        await using var connection = await arranging.GetRequiredService<ITaskStorageProvider>()
            .OpenConnectionAsync(ConnectionPlane.Heartbeat, Token);
        arranging.GetRequiredService<IControlStatements>().Register(connection, id, Lease, labels: null);
        return id;
    }

    public async Task<ClaimResult> ClaimAsync(Guid instanceId, int maxTasks = 16, params string[] tools)
    {
        await using var connection = await OpenAsync(ConnectionPlane.InstanceLoop);
        return await Dialect.ClaimAsync(
            connection, instanceId, tools.Length == 0 ? [Tool] : tools, maxTasks, Token);
    }

    /// <summary>Enqueues one task and lets the instance claim it; only that task may be queued.</summary>
    public async Task<Guid> ClaimNewAsync(Guid instanceId)
    {
        var id = await EnqueueAsync();
        var claim = await ClaimAsync(instanceId);
        Assert.Equal(id, Assert.Single(claim.Tasks).TaskId);
        return id;
    }

    public async Task<MoveOutcome> MoveAsync(
        Guid taskId,
        TaskTerminalStatus status = TaskTerminalStatus.Completed,
        TaskTerminalReason reason = TaskTerminalReason.None,
        Guid? owner = null,
        string? message = null,
        byte[]? result = null,
        TimeSpan? ttl = null,
        TimeSpan? retention = null)
    {
        await using var connection = await OpenAsync();
        return await Dialect.MoveAsync(
            connection,
            new MoveRequest(
                taskId,
                status,
                reason,
                message,
                result is null ? default(ReadOnlyMemory<byte>?) : result,
                owner,
                ttl ?? Hour,
                retention ?? Hour),
            Token);
    }

    public async Task<TaskSnapshot?> ReadAsync(Guid taskId, string subject = Alice, string issuer = Issuer)
    {
        await using var connection = await OpenAsync();
        return await Dialect.ReadAsync(connection, taskId, issuer, subject, Token);
    }

    public async Task<bool> AskAsync(Guid taskId, Guid instanceId, Guid requestId, string? message = "waiting")
    {
        await using var connection = await OpenAsync();
        return await Statements.InsertInputRequestAsync(
            connection, taskId, instanceId, requestId, new byte[] { 4 }, message, Token);
    }

    public async Task<AnswerWriteOutcome> AnswerAsync(
        Guid taskId, Guid requestId, string subject = Alice, byte answer = 5)
    {
        await using var connection = await OpenAsync();
        return await Dialect.WriteAnswerAsync(
            connection, taskId, requestId, Issuer, subject, new[] { answer }, Token);
    }

    public Task<long> CountAsync(string table, string? where = null) =>
        Admin.ScalarAsync<long>(
            $"SELECT count(*) FROM mcptasks.{table}" + (where is null ? string.Empty : $" WHERE {where}"));

    /// <summary>Marks the instance row dead, as the reaper or a drain would.</summary>
    public Task<int> EndInstanceAsync(Guid instance, string reason) =>
        Admin.ExecuteAsync(
            $"UPDATE mcptasks.instances SET state = 'dead', dead_reason = '{reason}' " +
            $"WHERE instance_id = '{instance}'");
}
