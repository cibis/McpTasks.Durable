# McpTasks.Sample.Server

The reference MCP server (REF-002) and the system under test of `tests/McpTasks.SystemTests`. Owned
by `reference`. This file and `deploy/compose/README.md` are the **configuration surface** the
system tests rely on: keep them stable.

It runs on PostgreSQL (default) or SQL Server, chosen by `Tasks__Provider` (REF-013). Tools,
endpoints, logs and metrics are the same on both. Instead of polling between instances it can use
the optional Azure Service Bus broker (`ServiceBus__Namespace`, see **The broker**, REF-040), with
either database (SQL Server or Azure SQL).

## Run

With Docker Compose (database, migrate job, two instances): see `deploy/compose/README.md`.

Without containers, against your own database (the sample calls `UseDataProtection()`, so the
application name and key ring must be the same on every instance):

```bash
cd samples/McpTasks.Sample.Server
export ConnectionStrings__Tasks="Host=…;Database=…;Username=<schema owner>;Password=…"
dotnet run -- migrate
export ConnectionStrings__Tasks="Host=…;Database=…;Username=mcptasks_app;Password=…"
export Sample__TrustOwnerHeader=true     # local use only, see below
dotnet run
```

`migrate` creates the role `mcptasks_app` without login; enable it before the server starts
(`ALTER ROLE mcptasks_app LOGIN PASSWORD '…'`).

The project has no launch settings and sets no URL, so unless your environment sets one (such as
`ASPNETCORE_URLS`), `dotnet run` listens on `http://localhost:5000`, this machine only. Keep it that
way: the sample has no authentication (see **Callers**), and MCP advises a local server to bind to
localhost. The image listens on port 8080 of its container; Compose publishes it on 127.0.0.1.

On SQL Server, set `Tasks__Provider=sqlserver` and SqlClient connection strings, create the database
first, and add the server's user to the role `mcptasks_app` after the first `migrate`
(`docs/guides/sqlserver.md`):

```bash
export Tasks__Provider=sqlserver
export ConnectionStrings__Tasks="Server=…;Database=…;User Id=<migrate login>;Password=…"
```

## The broker

Azure Service Bus is an Azure service and is tested only in Azure; there is no local run. See
`docs/guides/signal-broker.md`.

```bash
export ServiceBus__Namespace="<namespace>.servicebus.windows.net"      # turns the broker on
export Sample__ManagedIdentityClientId="<client id>"                    # optional: a user-assigned identity
dotnet run
```

- Sign-in is `DefaultAzureCredential`: the managed identity in Azure, your own `az login` locally.
  The identity needs `Azure Service Bus Data Sender` and `Azure Service Bus Data Receiver`.
- The broker needs the queues `work` and `signals` (session-enabled), created by the deployment.
  `migrate` and `prestop` do not use it.
- The Service Bus broker is tested in Azure with Azure SQL; PostgreSQL in broker mode is tested
  locally only, with an in-memory broker (DD-14).

## Commands

| Command | Does |
|---|---|
| `/app/mcp-server` | Serves. Fails to start if the database is unreachable or the schema is missing. |
| `/app/mcp-server migrate` | Applies the library's schema, then creates the key ring table `mcp_server.data_protection_keys` and its first key. Needs a login that may create schemas and roles (SQL Server: and alter the database). Safe to repeat. Exit code 0 on success. |
| `/app/mcp-server prestop` | Asks the running server to drain, waits `Tasks__PreStopDelaySeconds` (15), exits 0. Run it as the server's user, with the same configuration. |

## Endpoints (port 8080 in the image)

| Path | Content |
|---|---|
| `/mcp` | MCP, stateless Streamable HTTP, protocol revision 2026-07-28. |
| `/health/live`, `/health/ready`, `/health/startup` | 200 `Healthy` or 503 `Unhealthy`. Ready is 503 while draining, fenced or without the database; live stays 200. |
| `/sample/metrics` | The library's metrics as JSON, only with `Sample__ExposeMetrics=true`. |

## Configuration

| Setting (environment variable) | Default | Meaning |
|---|---|---|
| `ConnectionStrings__Tasks` | required | Main connection; for `migrate`, the schema owner's. |
| `ConnectionStrings__TasksControl` | unset | PostgreSQL only: direct connection for the three control connections, when the main one goes through PgBouncer. The server fails to start if it is set with `sqlserver`. |
| `Tasks__Provider` | `postgresql` | `postgresql` or `sqlserver` (any casing), for serving and `migrate`. Anything else fails the start. |
| `ServiceBus__Namespace` | unset (no broker) | Optional. The fully qualified Service Bus namespace, `<namespace>.servicebus.windows.net`. When set, the Service Bus broker (queues `work` and `signals`) replaces the polling between instances, with either provider. |
| `ServiceBus__WorkQueueName` | `work` | Optional work queue name; blank keeps the default. Used only with `ServiceBus__Namespace`. |
| `ServiceBus__SignalQueueName` | `signals` | Optional signal queue name (session-enabled); blank keeps the default. Used only with `ServiceBus__Namespace`. |
| `Sample__ManagedIdentityClientId` | unset | Client id of the user-assigned managed identity for Service Bus. Blank: `DefaultAzureCredential` with its default chain. |
| `Tasks__*` | library defaults | Every library option (architecture §10), e.g. `Tasks__LeaseSeconds`, `Tasks__SelfFenceAfterSeconds`, `Tasks__MaxConcurrentTasks`, `Tasks__MaxQueuedPerOwner`, `Tasks__AdmissionMaxWait` (`hh:mm:ss`), `Tasks__MainPoolMax`, `Tasks__PreStopEndpoint`. |
| `Tasks__TerminationGracePeriodSeconds` | 30 | Set it to the platform's stop timeout. The sample also uses it as the host shutdown timeout. |
| `Tasks__InstanceLabels__<key>` | `name` = instance name | Stored on the instance row. |
| `Tasks__AllowedOrigins__0`, `__1`, … | none | The origins allowed on `/mcp`. See **Browser clients**. |
| `Sample__InstanceName` | `CONTAINER_APP_REPLICA_NAME` if set (Azure Container Apps), else the machine (container host) name | The name in logs, tool results and the `name` label. Compose sets `app1`, `app2` explicitly. |
| `Sample__TrustOwnerHeader` | `false` | See **Callers**. |
| `Sample__ExposeMetrics` | `false` | Serves `/sample/metrics`. |
| `Sample__DatabaseWaitSeconds` | `0` (off) | SQL Server only, 0 to 600. Before serving, waits up to this many seconds for the database to answer (retries 2 s, doubling, at most 15 s apart), for a serverless Azure SQL database that auto-paused. Not applied to `migrate` or `prestop`. If it expires, the server does not start. |
| `Sample__BusyMarker__StorageAccount` | unset (off) | Optional scale-to-zero busy marker (REF-046 to REF-051). The Storage account name (3 to 24 lowercase letters and digits). While the instance has running or waiting tasks or queued tasks, it sends a message (time to live 90 s) every 30 s to the queue so that an Azure Container Apps queue scale rule does not scale it in; when idle it clears the queue every 30 s (the scaler counts expired messages Storage has not deleted yet). Signs in with the managed identity or developer sign-in (needs `Storage Queue Data Contributor`: send and clear). Decided from in-process metrics; no database access. |
| `Sample__BusyMarker__QueueName` | `busy` | The queue of the marker (3 to 63 lowercase letters, digits, single dashes). Created by infrastructure, not by the app. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset (off) | Optional (REF-041). When set, exports the library's metrics and traces over OTLP (e.g. `http://localhost:4317`); the other standard `OTEL_EXPORTER_OTLP_*` variables apply. See `docs/guides/monitoring.md`. |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | unset (off) | Optional (REF-041). When set, exports the same metrics and traces to Azure Monitor / Application Insights. |
| `Sample__DataProtectionApplicationName` | `mcp-tasks-sample` | Must be equal on all instances. |
| `Sample__DataProtection__KeyVaultKeyId` | unset | Optional. The full Azure Key Vault key identifier, `https://<vault>.vault.azure.net/keys/<name>` with or without `/<version>`. When set, the key ring is wrapped with that key, for serving and for `migrate`. Not an absolute `https` URI with a `/keys/<name>` path: the start (and `migrate`) fails and names the setting. |
| `Sample__DataProtection__ManagedIdentityClientId` | unset | Optional. Client id of a user-assigned managed identity. Blank: `DefaultAzureCredential` with its default chain. |

The sample calls `o.UseDataProtection()`, so it encrypts stored requests; that is why it needs a key
ring. The library itself does not require one (request protection is optional, DD-12). The key ring
stays in the task database. Without `Sample__DataProtection__KeyVaultKeyId` it is stored
**unencrypted**, and outside the Development environment the server logs one warning at start. With
it, the keys are wrapped with the Key Vault key. Authentication to Key Vault is the managed identity
(or, locally, your own sign-in through `DefaultAzureCredential`); no secret is read from
configuration. The identity needs only the permission to wrap and unwrap with that one key (for
example the role Key Vault Crypto Service Encryption User on the key). Use the same identity for
`migrate` and the servers. See `docs/guides/data-protection.md`.

## Callers

The sample has **no authentication**.

- `Sample__TrustOwnerHeader=true` (tests and local use only): the owner of a request is the value of
  the header `X-Sample-Owner`, with any text. A request without it is refused with `-32600`. Anyone
  can claim to be anyone.
- `false` (default): the library's default owner resolver applies, which requires an authenticated
  user, so every task call is refused until you add authentication.

A task is visible only to its owner, on every instance. The `tasks/get` rate limit (5/s, burst 20)
is per owner and instance: a test that polls many tasks uses several owners or raises
`Tasks__GetRateLimitPerSecond` and `Tasks__GetRateLimitBurst`.

`tasks/update` and `tasks/cancel` are rate limited per owner and instance in the same way, and the size
of what a client sends is bounded. A larger body is refused:

| Setting | Default | What it does |
|---|---|---|
| `Tasks__WriteRateLimitPerSecond` | 5 | Update and cancel calls per second per owner (like get). |
| `Tasks__WriteRateLimitBurst` | 20 | Burst of update and cancel calls per owner. |
| `Tasks__MaxArgumentsBytes` | 1 MiB | Largest accepted size of the stored tool arguments of a task. |
| `Tasks__MaxAnswerBytes` | 256 KiB | Largest accepted size of one answer to an input request. |

## Browser clients

`/mcp` answers `403` to a request with an `Origin` header that is not listed, and none is listed by
default. A client outside a browser sends no such header and needs nothing. The other endpoints are
not checked.

- List an origin as a browser sends it, for example `Tasks__AllowedOrigins__0=https://app.example.com`:
  `scheme://host`, with `:port` only if it is not the scheme's default, in ASCII, without a trailing
  slash or path. `*`, `null` and any other form, an empty value included, stop the start.
- A client on another origin also needs CORS on `/mcp`. The sample configures none, so listing the
  origin is not enough for it: add a CORS policy in your own server.

## Calling it

Each request is a `POST /mcp` with these headers (without `Mcp-Method` the reply is HTTP 400,
`-32020`):

```
Content-Type: application/json
Accept: application/json, text/event-stream
MCP-Protocol-Version: 2026-07-28
Mcp-Method: tools/call            (the JSON-RPC method)
Mcp-Name: sleep                   (the tool name; for tasks/* the task ID)
X-Sample-Owner: alice
```

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{
  "name":"sleep","arguments":{"seconds":5,"marker":"m-1"},
  "_meta":{
    "io.modelcontextprotocol/protocolVersion":"2026-07-28",
    "io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"},
    "io.modelcontextprotocol/clientCapabilities":{
      "elicitation":{},
      "extensions":{"io.modelcontextprotocol/tasks":{}}}}}}
```

`tasks/get`, `tasks/cancel` take `{"taskId":…, "_meta":…}`. `tasks/update` adds
`"inputResponses":{"<request key>":{"action":"accept","content":{"answer":"Bob"}}}`. Replies and
errors are those of `src/McpTasks.Durable/Protocol/Contracts/README.md`. A reply may be
plain JSON or a server-sent event (`data:` line); accept both.

## Tools

`marker` is optional free text that comes back in logs, and in the result of `sleep` and `ask`. A
tool is not told its task ID: use a unique marker to follow one call.

| Tool | Arguments | Behaviour |
|---|---|---|
| `sleep` | `seconds`, `marker` | Waits, honouring cancellation. Once a second it logs `tool_tick` and reports the status message `running on <instance>: <i>/<n> s` (stored at most every 15 s; the first one at once). Result text: `slept <n> s on <instance>; marker=<marker>`. |
| `ask` | `question`, `marker` | Asks one elicitation with a string property `answer`. Result text: `answer '<answer>' received on <instance>; marker=<marker>`, or `no answer (<action>) on <instance>; marker=<marker>`. |
| `work` | `marker`, `minSeconds` (default 60), `maxSeconds` (default 120) | For a visual test (MCP Inspector). Runs a random whole number of seconds `n` between min and max inclusive, drawn once per run, honouring cancellation. Every 5 s it logs `tool_tick` and reports the status message `<marker>: <i>/<n> s on <instance>` (`none` without a marker; stored at most every 15 s). Result text: `work <marker> finished on <instance>: planned <n> s, ran <m> s, started <time>, ended <time>` (UTC, round-trip format `O`, e.g. `2026-12-01T10:00:00.0000000Z`). Needs `1 <= min <= max <= 600`; otherwise it throws and the task is `completed` with `result.isError: true`. |
| `fail` | `marker` | Throws. The task is `completed` with `result.isError: true`. |
| `big` | `marker` | Returns more than 1 MiB, which is not stored. The task is `completed` with `result.isError: true`; the text names the limit and asks for a link. |

`ask` needs form elicitation: the `tools/call` that creates the task must declare the capability
`elicitation`, as `{}` or with `form`, in its `clientCapabilities` (what later requests declare does
not count). Without it no input is requested: the run ends with `outcome=failed` and the task is
`completed` with `result.isError: true`. The sample does not check the capability first; for a tool
that can do without the input, see **Tools that ask for input** in `docs/guides/postgresql.md`.

## Logs

One line per event on stdout, starting with a UTC timestamp (`yyyy-MM-ddTHH:mm:ss.fffZ`). The part
from the event name on is stable:

```
… tool_started tool=sleep marker=m-1 instance=app1
… tool_tick tool=sleep marker=m-1 instance=app1 second=1
… tool_ended tool=sleep marker=m-1 instance=app1 outcome=completed|cancelled|failed
… task_ended taskId=<32 hex> tool=sleep status=Completed|Failed|Cancelled reason=None|ToolError|Drained|… instance=app1 instanceId=<uuid>
```

- `tool_started` appears once per run of a tool, on the instance that claimed the task: the way to
  check that no task is claimed twice (CH-15) and that a fenced instance runs nothing (CH-04).
- `task_ended` comes from the terminal callback: **best effort**, on the instance that ended the
  task, and after a cross-instance cancel not the one that ran the tool. Tasks ended by the reaper
  are not guaranteed to appear. Use `tasks/get` for outcomes.
- Messages of the library itself are not part of this contract.

## Metrics

`GET /sample/metrics` returns the library's meter (names in architecture §12), summed in memory
since the process started: an array of
`{"name","kind","tags","count","value","max","buckets"}`.

| `kind` | `value` | `buckets` |
|---|---|---|
| `counter` | total | null |
| `histogram` | sum | cumulative counts per upper bound in seconds: `0.005 … 0.5, 1, 2, 5, 10 … 1800` |
| `observable` | current value, read by this request | null |

- A series appears with its first measurement: no `mcptasks.fence.events` series means no fence.
- Heartbeat p99 below 1 s (LT-L2): `buckets["1"] >= 0.99 * count` of
  `mcptasks.heartbeat.duration`. For a time window, subtract two snapshots.
- Refusals: `mcptasks.calls.rejected` with tag `reason` (`shed`, `rate_limited`, …).
- Counts are per process and reset when it restarts. A drained, killed or paused instance cannot be
  read.

## Not available

There is no test hook to pause an instance between its row lock and the claim (CH-05): the library
offers none.
