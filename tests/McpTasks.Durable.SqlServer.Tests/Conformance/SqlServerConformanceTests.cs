using McpTasks.Conformance;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.SqlServer.Tests.Conformance;

/// <summary>
/// The conformance suite on SQL Server (CNF-004, CNF-005); each derived class has its own container.
/// With <c>MCPTASKS_SERVICEBUS_NAMESPACE</c> set, its instances run in broker mode with the real Service
/// Bus broker (CNF-014), on a queue pair the fixture holds for its whole class (<see cref="ServiceBusQueuePairs"/>).
/// </summary>
public sealed class SqlServerFixture : SqlServerDurableTasksFixture
{
    private ServiceBusQueuePair? _pair;

    protected override string Image => SqlServerServer.DefaultImage;

    protected override void UseProvider(DurableTasksOptions options, string connectionString) =>
        options.UseSqlServer(connectionString);

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        if (ServiceBusQueuePairs.IsReal)
        {
            _pair = await ServiceBusQueuePairs.TakeAsync(TestContext.Current.CancellationToken);
        }
    }

    protected override void ConfigureServices(IServiceCollection services, ConformanceInstance instance)
    {
        if (_pair is { } pair)
        {
            ServiceBusQueuePairs.Register(services, pair);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        finally
        {
            if (_pair is { } pair)
            {
                _pair = null;
                await ServiceBusQueuePairs.ReturnAsync(pair, [], CancellationToken.None);
            }
        }
    }
}

public sealed class StoreTests(SqlServerFixture fixture) : TaskStoreConformanceTests<SqlServerFixture>(fixture);

public sealed class CrossInstanceTests(SqlServerFixture fixture)
    : CrossInstanceConformanceTests<SqlServerFixture>(fixture);

public sealed class DurableTests(SqlServerFixture fixture)
    : DurableTasksConformanceTests<SqlServerFixture>(fixture);
