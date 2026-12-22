# McpTasks.Durable

Durable [MCP Tasks](https://modelcontextprotocol.io) for .NET. A queue in your database (PostgreSQL or SQL
Server) that every server instance claims work from, crash detection that fails lost work quickly and
clearly, and cross-instance cancellation, with the database as the only dependency.

The official C# MCP SDK ships an in-memory task store. Behind a load balancer, a task created on one instance
is invisible to the others, answers and cancels cannot reach the instance that runs the tool, and a crashed
instance leaves its tasks "working" until their TTL. `WithDurableTasks` implements the SDK's task store as a
queue in a shared database and runs each task on whichever instance claims it. A task whose instance is lost
fails with a clear reason; it is never run a second time.

## Packages

Five packages:

| Package | Use |
|---|---|
| `McpTasks.Durable` | The library: store, protocol handling, queue and claim, lifecycle loops, health checks, telemetry. No database driver. |
| `McpTasks.Durable.PostgreSql` | PostgreSQL 14+ provider. |
| `McpTasks.Durable.SqlServer` | SQL Server 2019+ and Azure SQL Database provider. |
| `McpTasks.Durable.AzureServiceBus` | Optional signal broker on Azure Service Bus Standard. It replaces polling between instances; register it with `AddMcpTasksAzureServiceBus(...)`. Works with either provider. |
| `McpTasks.Conformance` | xUnit suite that checks any task store implementation. |

Broker mode against polling mode (measured on Azure SQL with Service Bus): idle database load is about 75 to 80 % lower,
a cancel or an answer reaching another instance takes tens of milliseconds instead of hundreds, and a sustained load
with many instances and long tasks used about 37 % fewer statements. At high task rates (25 tasks/s and more, measured
locally) the difference is small. Polling mode is simpler and needs no Service Bus; see the [signal broker guide](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/signal-broker.md).

A `dotnet new` template package (`McpTasks.Templates`) follows in a later release.

Install the library and one provider, for example
`dotnet add package McpTasks.Durable --prerelease` and
`dotnet add package McpTasks.Durable.PostgreSql --prerelease`.

## Getting started

A durable task is an ordinary MCP tool; any instance can claim and run it. Honour the `CancellationToken`:

```csharp
[McpServerToolType]
public class ReportTools
{
    [McpServerTool(Name = "build_report")]
    public async Task<string> BuildReportAsync(int pages, CancellationToken cancellationToken)
    {
        for (var i = 1; i <= pages; i++)
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);   // your real work
        return $"report with {pages} pages";
    }
}
```

```csharp
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.PostgreSql;          // SQL Server: McpTasks.Durable.SqlServer and o.UseSqlServer(...)

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<ReportTools>()
    .WithDurableTasks(o =>
    {
        o.UsePostgreSql(builder.Configuration.GetConnectionString("Tasks")!);
        // Default owner = token issuer + subject: needs ASP.NET Core authentication (e.g. JWT bearer) on /mcp.
        // OwnerShared: one owner for all callers, no authentication, everyone sees every task. Trial only.
        o.OwnerShared("my-team");
    });

var app = builder.Build();
// Handles `migrate` (creates the schema) and `prestop` (starts a drain).
if (await app.RunDurableTasksCommandAsync(args) is { } exitCode) { return exitCode; }
app.MapMcp("/mcp");
await app.RunAsync();
return 0;
```

On SQL Server, create the database first, turn on `READ_COMMITTED_SNAPSHOT` (the server does not start without it)
and use two logins, one for `migrate` and one for the application; the
[SQL Server guide](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/sqlserver.md) has the steps.

Run `dotnet run -- migrate` once with a login that may create schemas, then `dotnet run`. A client creates a
task with `tools/call` (declaring the tasks extension) and polls `tasks/get` until the status is `completed`,
`failed` or `cancelled`.

This is the trial setup. Before real users:

- **Owner.** `OwnerShared` lets every caller see and cancel every task. Authenticate callers and remove it, so
  each user sees only their own tasks (the default owner is the token's issuer and subject), or use
  `OwnerBy("<claim>")` to scope tasks by tenant. `IMcpTaskOwnerResolver` replaces the rule completely.
- **Stored requests** (tool name, arguments, owner) are plain JSON until you call `o.UseDataProtection()`, which
  needs a shared Data Protection key ring and one application name on every instance, or register your own
  `IMcpTaskRequestProtector`. Results, answers and status messages are never encrypted by the library.

More is in the [repository](https://github.com/cibis/McpTasks.Durable), not in the packages:

- Guides: [getting started](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/getting-started.md), [PostgreSQL](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/postgresql.md),
  [SQL Server](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/sqlserver.md), [signal broker](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/signal-broker.md),
  [authentication](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/authentication.md) and [Data Protection](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/data-protection.md).
- Operating it: metrics come from the meter `McpTasks` and traces from the activity source `McpTasks`
  ([monitoring](https://github.com/cibis/McpTasks.Durable/blob/main/docs/guides/monitoring.md)). A task of a crashed
  instance fails with the reason `instance_dead` about 95 to 100 seconds after the crash with the default
  settings; until then it still shows `working`.
- Sample servers ([plain](https://github.com/cibis/McpTasks.Durable/blob/main/samples/McpTasks.Sample.Server), [authenticated](https://github.com/cibis/McpTasks.Durable/blob/main/samples/McpTasks.Sample.Authenticated),
  [runtime board](https://github.com/cibis/McpTasks.Durable/blob/main/samples/McpTasks.RuntimeBoard)) and the Docker Compose deployments.
- Deploying to Azure: the Bicep files and scripts are in the repository only. Start with the
  [Azure setup](https://github.com/cibis/McpTasks.Durable/blob/main/deploy/azure/SETUP.md).
- The architecture and the specifications.

## Status

Version 1.0.0. The `dotnet new` template follows in a later release; see the known issues in the repository.
