# Getting started

From an empty project to a durable task you can call, and the three steps to take before real users. The
code below is the trial setup: no authentication, no encryption of stored requests. Requirements: REF-037
(this guide), REF-038 (the samples).

## Install

```bash
dotnet add package McpTasks.Durable --prerelease
dotnet add package McpTasks.Durable.PostgreSql --prerelease   # or McpTasks.Durable.SqlServer
```

The broker is a separate package: `McpTasks.Durable.AzureServiceBus` (optional with PostgreSQL and
SQL Server). To choose between polling and the broker, read "When broker mode is worth it" in
[`signal-broker.md`](signal-broker.md#when-broker-mode-is-worth-it).

## A tool

A durable task is an ordinary MCP tool. The library stores the call in your database, and any server
instance can claim and run it. A tool honours its `CancellationToken`, because cancelling the task cancels it:

```csharp
[McpServerToolType]
public class ReportTools
{
    [McpServerTool(Name = "build_report")]
    public async Task<string> BuildReportAsync(
        int pages, IProgress<ProgressNotificationValue> progress, CancellationToken cancellationToken)
    {
        for (var i = 1; i <= pages; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);   // your real work
            progress.Report(new ProgressNotificationValue
            {
                Progress = i,
                Total = pages,
                Message = $"page {i} of {pages}",
            });
        }
        return $"report with {pages} pages";
    }
}
```

A progress notification with a `Message` becomes the task's status message, which `tasks/get` returns
while the task runs (PRO-055). Status messages are stored on a change of state and otherwise at most once
per `StatusMessageInterval` (15 seconds by default, an option of `DurableTasksOptions`), and the latest
value wins: a client may see fewer values than the tool sent.

## Registration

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

`OwnerShared("my-team")` gives every caller the same owner, so no authentication is needed. It is for a
trial or a trusted network only (see **Before real users**).

## Migrate and run

```bash
dotnet run -- migrate     # once, with a login that may create schemas
dotnet run
```

`migrate` needs the schema-owner login; the running servers use the application login that `migrate`
sets up, which can only use the schema. Both logins, and the connection settings, are described in the
[PostgreSQL guide](postgresql.md) and the [SQL Server guide](sqlserver.md).

## Calling it

Each request is a `POST /mcp` with these headers (without `Mcp-Method` the reply is HTTP 400):

```
Content-Type: application/json
Accept: application/json, text/event-stream
MCP-Protocol-Version: 2026-07-28
Mcp-Method: tools/call            (the JSON-RPC method)
Mcp-Name: build_report            (the tool name; for tasks/* the task ID)
```

The body declares the tasks extension in `_meta`; that is what makes the call a task:

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{
  "name":"build_report","arguments":{"pages":3},
  "_meta":{
    "io.modelcontextprotocol/protocolVersion":"2026-07-28",
    "io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"},
    "io.modelcontextprotocol/clientCapabilities":{
      "extensions":{"io.modelcontextprotocol/tasks":{}}}}}}
```

- The reply may be a server-sent event (a `data:` line carrying the JSON); accept both that and plain
  JSON. It holds the task, with its `taskId`.
- **Poll** with `tasks/get` (`Mcp-Method: tasks/get`, `Mcp-Name: <taskId>`, params `{"taskId":"…","_meta":…}`)
  until the status is `completed`, `failed` or `cancelled`. Every reply for a task that has not ended
  carries `pollIntervalMs`: wait that long before the next poll, and use the latest one. Polling faster is
  refused with a retryable error (`rate_limited`).
- **Cancel** with `tasks/cancel` and the same params. The tool's token is cancelled, on whichever instance
  runs it.

The [sample server README](../../samples/McpTasks.Sample.Server/README.md#calling-it) has the full headers,
the other methods and more examples. The exact replies and errors are the protocol contract in
`src/McpTasks.Durable/Protocol/Contracts/README.md`.

## When things go wrong

- **Refused calls are retryable.** When the fleet is full the server answers with a retryable error and
  `retryAfterSeconds`. Retry with exponential backoff and jitter.
- **Lost work fails; it is not run a second time.** A task whose instance is lost ends as `failed`, with
  an error whose `data.reason` says why: `instance_dead` (its instance stopped heartbeating), `drained`
  (the instance was shut down and the task did not finish within the grace period), `fenced` (the
  instance lost contact with the database and stopped itself), and for tasks that ran their course
  `tool_error`, `ttl` or `input_timeout`. Decide in the client whether to resubmit.
- **A tool that throws** ends the task as `completed` with `result.isError: true`, like any MCP tool
  result.

## Before real users

The trial setup has two open doors. Close them in this order.

1. **Authentication and the default owner.** Replace `OwnerShared` with authentication, so that each caller
   sees only their own tasks. With no owner option, the owner is the token's issuer and subject, taken from
   the verified user. The host verifies the tokens; see the [authentication guide](authentication.md) and
   its working example, `samples/McpTasks.Sample.Authenticated`.
2. **`OwnerBy("<claim>")` for tenants.** When the callers of one organisation should share their tasks, call
   `o.OwnerBy("tid")` (or the claim your tokens carry): the owner is the token's issuer and the value of that
   claim. Anyone with the same claim value sees and cancels the same tasks. If neither fits, register your
   own `IMcpTaskOwnerResolver`. The table of options is in the [authentication guide](authentication.md#owner-options).
3. **Request protection.** The stored request (tool name, arguments, owner) is written as **plain JSON**
   unless you protect it: call `o.UseDataProtection()` (and configure a shared Data Protection key ring,
   one application name on every instance) or register your own `IMcpTaskRequestProtector`, for example one
   that calls a key vault. Results, answers to input requests and status messages are **never encrypted**
   by the library in any mode. See the [Data Protection guide](data-protection.md).

### The two startup warnings

| Warning | Meaning |
|---|---|
| Stored requests are unencrypted (event id 3) | No protector is in use. Logged once at start. Choose step 3, or accept it for data that is not sensitive. |
| Every caller can see and cancel every task (event id 4) | `OwnerShared` is in effect. Logged once at start. Choose step 1 or 2. |

### Switching modes

Changing between plain and protected requests, or to another protector, needs the queue drained first: an
instance reads only the format its own configuration writes, and refuses a request written in the other
one, which fails that task with a clear message. Plan the change as a deployment with an empty queue
([DD-12](../decisions/DD-12-optional-request-protection-and-owner-options.md)).

## Next steps

- Run the sample server on two instances with Docker Compose:
  [deploy/compose/README.md](../../deploy/compose/README.md).
- The sample server and its tools: [samples/McpTasks.Sample.Server/README.md](../../samples/McpTasks.Sample.Server/README.md).
- A server that verifies bearer tokens: [authentication guide](authentication.md).
- A tool that asks the user a question: [input-requests.md](input-requests.md).
- The databases: [PostgreSQL](postgresql.md), [SQL Server](sqlserver.md).
- Encryption of stored requests: [Data Protection](data-protection.md).
