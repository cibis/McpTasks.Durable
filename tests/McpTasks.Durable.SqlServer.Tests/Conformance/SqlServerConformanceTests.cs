using McpTasks.Conformance;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.SqlServer.Tests.Conformance;

/// <summary>The conformance suite on SQL Server (CNF-004, CNF-005); each derived class has its own container.</summary>
public sealed class SqlServerFixture : SqlServerDurableTasksFixture
{
    protected override string Image => SqlServerServer.DefaultImage;

    protected override void UseProvider(DurableTasksOptions options, string connectionString) =>
        options.UseSqlServer(connectionString);
}

public sealed class StoreTests(SqlServerFixture fixture) : TaskStoreConformanceTests<SqlServerFixture>(fixture);

public sealed class CrossInstanceTests(SqlServerFixture fixture)
    : CrossInstanceConformanceTests<SqlServerFixture>(fixture);

public sealed class DurableTests(SqlServerFixture fixture)
    : DurableTasksConformanceTests<SqlServerFixture>(fixture);
