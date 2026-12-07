global using Xunit;
global using McpTasks.Durable.SqlServer.Tests.ControlPlane;
global using McpTasks.Durable.SqlServer.Tests.Database;
global using McpTasks.Durable.SqlServer.Tests.Provider;
global using static McpTasks.Durable.SqlServer.Tests.ControlPlane.RunningControlPlane;
global using static McpTasks.Durable.SqlServer.Tests.Provider.ProviderDatabase;
// For the test files both provider projects compile.
global using TestServer = McpTasks.Durable.SqlServer.Tests.Database.SqlServerServer;

// One server for the project: a container per test class would not fit in memory. Each test has a
// database of its own. Tests about the whole server (diagnostics) have a server of their own.
[assembly: AssemblyFixture(typeof(McpTasks.Durable.SqlServer.Tests.Database.SqlServerServer))]
