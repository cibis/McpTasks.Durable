namespace McpTasks.Durable.PostgreSql.Tests.Database;

/// <summary>A shared test class: here each one has a server of its own.</summary>
public interface IServerTests : IClassFixture<PostgreSqlServer>;
