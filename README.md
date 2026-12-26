# McpTasks.Durable

[![NuGet](https://img.shields.io/nuget/v/McpTasks.Durable?label=nuget)](https://www.nuget.org/packages/McpTasks.Durable)
[![CI](https://github.com/cibis/McpTasks.Durable/actions/workflows/pr.yml/badge.svg)](https://github.com/cibis/McpTasks.Durable/actions/workflows/pr.yml)
[![License: MIT](https://img.shields.io/github/license/cibis/McpTasks.Durable)](LICENSE)

Durable [MCP Tasks](https://modelcontextprotocol.io) for .NET. A queue in your database
(PostgreSQL or SQL Server) that every instance claims from, crash detection
that fails lost work quickly and clearly, and cross-instance cancellation. The database is the only
dependency. An optional signal broker (Azure Service Bus) replaces polling between instances.

## Why

The official C# MCP SDK ships an in-memory task store. Behind a load balancer, a task created
on one instance is invisible to the others, answers and cancels cannot reach the instance that
runs the tool, and a crashed instance leaves its tasks "working" until their TTL. This library
(`WithDurableTasks`) implements the SDK's task store as a queue in a shared database and runs each
task on whichever instance claims it ([DD-9](docs/decisions/DD-9-sdk-task-store.md)).

## Getting started

A durable task is an ordinary MCP tool. The library stores the call in your database, and any server
instance can claim and run it. The full walk-through, with the call details, is
[docs/guides/getting-started.md](docs/guides/getting-started.md).

```bash
dotnet add package McpTasks.Durable --prerelease
dotnet add package McpTasks.Durable.PostgreSql --prerelease   # or McpTasks.Durable.SqlServer
```

A tool honours its `CancellationToken`, because cancelling the task cancels it:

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

```bash
dotnet run -- migrate     # once, with a login that may create schemas
dotnet run
```

A client creates a task with `tools/call` (declaring the tasks extension), then polls `tasks/get` until the
status is `completed`, `failed` or `cancelled`. See [Client contract](#client-contract-short-version).

This is the trial setup. **Before real users**, replace the owner line with authentication, so that each user
sees only their own tasks ([authentication guide](docs/guides/authentication.md); `OwnerBy("<claim>")` scopes
tasks by tenant), and protect the stored requests, which are written as plain JSON until you call
`o.UseDataProtection()` or register an `IMcpTaskRequestProtector` ([Data Protection
guide](docs/guides/data-protection.md); [DD-12](docs/decisions/DD-12-optional-request-protection-and-owner-options.md)).

## Try it

Docker Compose starts the sample server with two instances, a migrate job and PostgreSQL or SQL
Server: see [deploy/compose](deploy/compose/README.md).

```bash
dotnet build
powershell -File eng/test-fast.ps1   # about 9 minutes, needs Docker
```

### Optional: the runtime board

A live local web page showing the instances and the tasks running on each (state, lease, progress
messages, queue, recent outcomes, events), for PostgreSQL and for SQL Server / Azure SQL. Local only: no
authentication, read-only database login, bound to `127.0.0.1`. Start it with the Compose profile
`board-postgres` or `board-sqlserver` ([how](deploy/compose/README.md#runtime-board-optional-ref-014)),
add `-WithBoard` to the Inspector scripts (all local modes), or use `Start-AzureEnv.ps1 -WithBoard` /
`eng/azure/Show-AzureBoard.ps1` for an Azure environment, and open <http://127.0.0.1:18090>:

```powershell
.\Start-InspectorEnv.ps1 -Mode auto -Sessions 2 -Instances 3 -WithBoard
```

![Runtime board: three instances share 50 tasks; app1 is killed, its 33 tasks fail fast, and new tasks run on app2 and app3](docs/images/demo.gif)

*Demo with the lease set to 30 s (the default is 90 s). The GIF is a few frames taken over about 80 s, not live video.*

### Optional: see it work in the MCP Inspector

`eng/inspector-e2e` is an optional end-to-end test that is not part of the build. It starts three
instances of the sample server and several [MCP Inspector](https://github.com/modelcontextprotocol/inspector)
windows, one per simulated client, and runs long tasks with live progress, cancellation, questions
sent back to the client, failing tools and oversized results, then checks the results and the server
logs and removes everything. It runs fully automatically (about 9 minutes, 4 without the failure scenarios) or lets you drive the
Inspector yourself. An optional mode (`-WithAuth`, needs the .NET 10 SDK) adds a real OAuth login against a local Keycloak with two users. It can also run against the sample server of an on-demand Azure environment (`-Target azure`). Needs Windows, Docker (not for the Azure target), Node.js and Chrome:
[setup and usage](eng/inspector-e2e/README.md), [the same tests by hand](eng/inspector-e2e/MANUAL-TESTS.md).

```powershell
cd eng\inspector-e2e
.\Start-InspectorEnv.ps1 -Mode auto -Sessions 2 -Instances 3
```

![Two tasks running with live progress, one per Inspector client](docs/images/inspector-e2e-tasks-running.png)

![The server asks the client a question while the task waits](docs/images/inspector-e2e-question-dialog.png)

### Optional: tests in Azure

`deploy/azure/` (Bicep), `.github/workflows/` and `eng/azure/` hold everything to run the same two test
tiers as locally, a fast one and a full one, against Azure SQL Database and Container Apps, with every
resource created and removed by code and a cost guard of under 1 USD per full run. One more tier, `broker` (the fast tier with the Azure Service Bus broker), runs
with `.\eng\azure\Invoke-AzureTier.ps1 -Tier broker` from your own `az login`; the GitHub workflows do
not run it. `.\eng\azure\Invoke-AzureParity.ps1 -Tier sqlserver|broker` runs the fast, full and Inspector
stages end to end on Azure SQL, without and with the broker (each created and dropped in one command). PostgreSQL is not
part of the Azure runs (PostgreSQL with the broker is tested locally), and Microsoft Entra ID is the only identity provider planned there (Keycloak is
local only). The scripts are used by hand with your own Azure login; the GitHub Azure workflow is started by hand; its fast and full tiers have passed on a hosted runner.
Developers can create and drop an
on-demand Azure environment (an Azure SQL database for the SQL Server test suites, or with `-Profile hosting`
the sample server on Container Apps) with their own `az login`: `.\eng\azure\Start-AzureEnv.ps1 -Name dev1` and
`.\eng\azure\Stop-AzureEnv.ps1 -Name dev1`. The guide, including what is needed on the Azure side, is
[deploy/azure/SETUP.md](deploy/azure/SETUP.md).

How the sample server runs in Azure: several Container Apps replicas of the same image behind one HTTPS
ingress, all sharing one Azure SQL database, which is the only point of coordination. An optional Azure
Service Bus (broker mode) carries only wake-ups and signals between the instances, never task data; the database
stays the only shared state.

Optional scale to zero (`Start-AzureEnv.ps1 -Name dev1 -Profile scale-to-zero`, SQL Server only, at most one
replica): the sample server runs no replica while no task runs, waits or is queued, and Azure SQL serverless pauses
after 15 minutes idle. Measured once on Azure (Canada East): the replica was gone about 6 minutes after the last
task ended, and the first call from idle, with the database paused, was answered in 27 s. See section 27 of
[deploy/azure/SETUP.md](deploy/azure/SETUP.md).

Broker mode against polling mode (measured on Azure SQL with Service Bus): idle database load is about 75 to 80 % lower,
a cancel or an answer reaching another instance takes tens of milliseconds instead of hundreds, and a sustained load
with many instances and long tasks used about 37 % fewer statements. At high task rates (25 tasks/s and more, measured locally) the
difference is small. Polling mode is simpler and needs no Service Bus. Details: [signal broker guide](docs/guides/signal-broker.md).

![The sample server on Azure Container Apps: two or more replicas behind one ingress, sharing one Azure SQL database, with an optional Azure Service Bus for signals](docs/images/azure-architecture.png)

## Packages

| Package | Contents |
|---|---|
| `McpTasks.Durable` | Store, pipeline, admission, queue and claim, lifecycle loops, health checks, telemetry. No database driver. |
| `McpTasks.Durable.PostgreSql` | PostgreSQL 14+ dialect, schema scripts, migration bundle. |
| `McpTasks.Durable.SqlServer` | SQL Server 2019+ / Azure SQL dialect, schema scripts, migration bundle. |
| `McpTasks.Durable.AzureServiceBus` | Signal broker on Azure Service Bus: work wake-ups, signals between instances, leader channel. |
| `McpTasks.Conformance` | xUnit conformance suite for any `IMcpTaskStore`, with Testcontainers fixtures. |
| `McpTasks.Templates` | `dotnet new mcp-tasks-server`. **Not in 1.0.0**: the template content is not written yet; it follows in a later release. |

## Client contract (short version)

- **Polling is the contract.** Notifications are best effort. Honour the `pollInterval` the
  server returns.
- **Refusals are retryable.** When the fleet is full the server returns a retryable error with
  `retryAfterSeconds`. Retry with exponential backoff and jitter.
- **Lost work fails, it is not retried.** A task whose instance is lost ends as `failed` with a
  `terminal_reason` (`instance_dead`, `drained`, `fenced`). Decide yourself whether to resubmit.

## Repository layout

| Path | What |
|---|---|
| `src/` | The five packages of 1.0.0 and the template package (not released yet). |
| `tests/` | Unit, provider and system (chaos + load) tests. Written from specs, not from source. |
| `samples/`, `deploy/` | Sample servers (plain, authenticated), runtime board, Docker Compose, Azure (Bicep and scripts). |
| `docs/` | Architecture, decisions, per-module specs, contracts. Start at [docs/README.md](docs/README.md). |
| `.claude/` | Claude Code configuration: module scopes, hooks, rules, skills. See [docs/working-with-claude.md](docs/working-with-claude.md). |

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Security issues: [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE)
