using McpTasks.Conformance;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.PostgreSql.Tests.Conformance;

/// <summary>The conformance suite on PostgreSQL (CNF-004, CNF-005); each derived class has its own container.</summary>
public sealed class PostgreSqlFixture : PostgreSqlDurableTasksFixture
{
    protected override string Image => Database.PostgreSqlServer.DefaultImage;

    protected override void UseProvider(DurableTasksOptions options, string connectionString) =>
        options.UsePostgreSql(connectionString);
}

public sealed class StoreTests(PostgreSqlFixture fixture) : TaskStoreConformanceTests<PostgreSqlFixture>(fixture);

public sealed class CrossInstanceTests(PostgreSqlFixture fixture)
    : CrossInstanceConformanceTests<PostgreSqlFixture>(fixture);

public sealed class DurableTests(PostgreSqlFixture fixture)
    : DurableTasksConformanceTests<PostgreSqlFixture>(fixture);
