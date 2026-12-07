namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// A shared test class: here its server is the assembly fixture. The class fixture makes classes wait
/// for each other in external database mode.
/// </summary>
public interface IServerTests : IClassFixture<ExternalClassGate>;
