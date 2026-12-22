# Hosting contracts — the public API

Owner: `hosting`. These are the only **public** types in the core package. Every addition or change
also updates `PublicAPI.Unshipped.txt` and `CHANGELOG.md`.

| Contract | Kind | Shape (prose) | Spec |
|---|---|---|---|
| `WithDurableTasks(this IMcpServerBuilder, Action<DurableTasksOptions>)` | extension method (`DurableTasksMcpServerBuilderExtensions`) | The only registration a host needs (see below); returns the builder. A repeat call only adds its delegate. | HST-001, HST-002, HST-005 |
| `DurableTasksOptions` | options class | One property per §10 setting with its default (`LeaseSeconds`, `HeartbeatIntervalSeconds`, `SelfFenceAfterSeconds`, `MaxConcurrentTasks`, `MaxWaitingTasks`, `MaxQueuedPerOwner`, `MaxQueuedTasks`, `AdmissionMaxWait`, `MaxInputWait`, `TaskTtl`, `FinishedRetention`, `MainPoolMax`, …); `InstanceLabels`. Binds from section `Tasks`; the delegate overrides configuration. `AdmissionMaxWait` and `FinishedRetention` are never null once resolved through `IOptions`. `ClaimBatchSize` above 16 has no effect (CTL-024). Resolving the options validates them, which requires a selected provider. | HST-004, HST-010…015 |
| `DurableTasksOptions.TerminationGracePeriodSeconds`, `DrainSafetyMargin` | `int` (default 30), `TimeSpan` (default 15 s) | The only source of the termination grace period. Drain window = grace period − margin, never below zero, counted from the drain start. Every host stop takes the whole window. | HST-015, HST-016, CTL-042, CTL-044 |
| `DurableTasksOptions.AllowedOrigins` | `IList<string>`, get only, empty by default | The origins allowed on the MCP endpoint; empty refuses every request with an `Origin` header. Binds as `Tasks__AllowedOrigins__0`, `__1`, …; the delegate adds to the configured entries or clears them. An entry that is not `scheme://host[:port]` (ASCII, non-default port only) fails startup. | HST-039, PRO-060 |
| `DurableTasksOptions.WriteRateLimitPerSecond`, `WriteRateLimitBurst` | `int` (default 5 / 20, at least 1) | Per-owner, per-instance token bucket shared by `tasks/update` and `tasks/cancel`, apart from the `tasks/get` bucket. Binds as `Tasks__WriteRateLimit…`. | HST-051 |
| `DurableTasksOptions.MaxArgumentsBytes`, `MaxAnswerBytes` | `int` (default 1 MiB / 256 KiB, 1 KiB to 16 MiB) | Largest stored `tools/call` request and largest stored answer, in UTF-8 JSON bytes before protection. The buffered request body limit is `MaxArgumentsBytes` + 64 KiB (no option). Owner issuer and subject: library constant of 400 characters each, no option. | HST-052, HST-053 |
| `DurableTasksOptions.PreStopDelaySeconds`, `PreStopEndpoint` | `int` (default 15, not negative), `string?` (null: derived from the application name) | How long `prestop` waits after the server acknowledged, and the pipe name or socket path both processes use. | HST-033, HST-037 |
| `McpTaskOwner` | record | `Issuer`, `Subject`. | HST-030 |
| `IMcpTaskOwnerResolver` | interface | Given the request context (SDK `MessageContext`), returns a `McpTaskOwner`. One registration (`AddSingleton`), before or after `WithDurableTasks`, replaces the default. Decides the owner of every client request, so it is also how a test sets the caller's identity. The default refuses a request without an authenticated user with `iss` and `sub` (or name identifier) with protocol error `-32600`. | HST-030, HST-038 |
| `IMcpTaskRequestProtector` | interface | Optional. `ProtectAsync` / `UnprotectAsync` over bytes (UTF-8 JSON of the request); every instance must be able to unprotect what any instance protected; `UnprotectAsync` throws on data that is not authentic. One registered in DI (before or after `WithDurableTasks`) wins over `UseDataProtection()`. With neither, no protector: plain JSON. | HST-040 |
| `IMcpTaskSignalBroker` | interface | Optional. `AnnounceWorkAsync(McpTaskWork)` (topic wake-up), `ReceiveWorkAsync(maxWait)` → `McpTaskWork?` (pulled only with a free slot; null when none within `maxWait`), `SendAsync(instanceId, McpTaskSignal)` (targeted; throws when not accepted), `SubscribeAsync(instanceId, onSignal)` → `IAsyncDisposable`; leader channel: `SendToLeaderAsync(McpTaskSignal)` (kept until the current leader receives it, also while no leader is subscribed; at least once; throws when not accepted), `SubscribeLeaderAsync(onSignal)` → `IAsyncDisposable` (at most one receiving subscriber in the deployment; a second waits, receiving nothing, until the first disposes or dies; disposing releases it). Contract: signals at least once (idempotent handlers); work messages are wake-ups, may be lost or duplicated; a signal waits while its instance is briefly away and may expire after the lease; no ordering; ids, tool names and a time only. One registered in DI (before or after `WithDurableTasks`) switches the instance to broker mode. | HST-045, HST-046, HST-049, HST-050 |
| `McpTaskWork`, `McpTaskSignal`, `McpTaskSignalKind` | records, enum | `McpTaskWork(ToolName)`; `McpTaskSignal(Kind, TaskId, RequestId = null, ToolName = null, ExpiresAt = null)`; `Cancelled`, `Answered`, `Ended`, and for the leader channel `InstanceRegistered` (`TaskId` = the instance id) and `TaskQueued` (`ToolName`, `ExpiresAt` set). | HST-045, HST-049 |
| `DurableTasksOptions.UseDataProtection()` | method → options | Selects the protector built on the host's `IDataProtectionProvider` (purpose `McpTasks.Durable.TaskRequest`). No `IDataProtectionProvider` registered: startup fails telling the host to call `AddDataProtection()`. The library never registers Data Protection itself. | HST-041, HST-014 |
| `DurableTasksOptions.OwnerBy(claimType)`, `OwnerShared(name)` | methods → options | Owner choices of the default resolver; last call wins; empty argument throws. `OwnerBy`: (`iss`, claim value), refused like the default when missing. `OwnerShared`: (`mcptasks:shared`, name) for every request, no authentication needed; logs a warning. A registered resolver wins. | HST-042, HST-044 |
| `IMcpTaskTerminalCallback` | interface | Called after a move commits, with a `TerminalTaskContext`. Async, best effort. Optional; the host registers it. | HST-031 |
| `TerminalTaskContext` | record | task id, owner, tool name, status, reason, timings (`queued_ms`, `run_ms`, `ended_at`), instance id. No result payload. | HST-031 |
| `TaskTerminalStatus` | enum | `Completed`, `Failed`, `Cancelled`. | STO-004 |
| `TaskTerminalReason` | enum | `None` (completed/cancelled), `ToolError`, `InstanceDead`, `Drained`, `Fenced`, `Ttl`, `InputTimeout`. | STO-004 |
| `RunDurableTasksCommandAsync(this IHost, string[] args, CancellationToken = default)` → `Task<int?>` | extension method (`DurableTasksHostExtensions`) | Runs `migrate` or `prestop` when it is the first argument and returns the exit code; otherwise does nothing and returns null. | HST-035, HST-036, HST-033 |

## What the host does

`WithDurableTasks` is the only durable-tasks registration. The host still:

- selects a provider in the delegate;
- optionally protects stored requests: `o.UseDataProtection()` plus `AddDataProtection()` and, outside
  Development, a key ring all instances share (`PersistKeysTo…`, or startup fails) **and** the same
  application name on each (`SetApplicationName`; not checked); or registers an
  `IMcpTaskRequestProtector`. With neither, requests are stored as plain JSON and one warning is logged;
- chooses the owner: authenticates callers so that the user has `iss` and `sub` (default), or
  `o.OwnerBy("claim")`, or `o.OwnerShared("name")`, or registers an `IMcpTaskOwnerResolver`;
- for a browser client, lists its origin in `AllowedOrigins` (none is allowed by default); a
  cross-origin one also needs the host's CORS policy on the MCP endpoint;
- runs the server commands, maps the health checks;
- sets `Tasks__TerminationGracePeriodSeconds` to the platform's value and
  `HostOptions.ShutdownTimeout` to at least that (else a warning).

## Server commands

The server's `Program.cs` calls the entry point between building and running. Dispose the host
before exiting (`await using`), or the log of a command may be lost:

```csharp
await using var app = builder.Build();
if (await app.RunDurableTasksCommandAsync(args) is { } exitCode)
{
    return exitCode;
}

// map endpoints (see Health checks), then run
```

- `migrate` calls `ITaskStorageProvider.ApplySchemaAsync`, never starts the host, and returns 0 or 1.
  The migrate job runs the same image with a connection string whose login may create the schema.
- `prestop` runs in a second process beside the server, with the same configuration (application
  name, `Tasks__PreStopEndpoint`, and outside Windows the same temporary directory) and the same
  account, and never starts the host. It reaches the running server over a local named pipe
  (Windows) or Unix domain socket (elsewhere), never a network port. The server calls
  `IDrainControl.BeginDrain` and acknowledges; the command then waits `PreStopDelaySeconds` and
  returns 0. Without an acknowledgement within 5 s it returns 1. The messages are internal
  (HST-033, HST-037).
- Two servers of one application on one machine need different `PreStopEndpoint` values; the second
  one on the same endpoint warns and runs without a listener.

## Health checks

The library registers the checks; the host maps the endpoints (HST-024). No public type is involved:
the names and tags are the contract. "Recently" is within 3 × `HeartbeatIntervalSeconds` (15 s).

| Check | Tag | Path the host maps | Healthy when |
|---|---|---|---|
| `mcptasks-live` | `live` | `/health/live` | the process responds and the heartbeat thread ticked recently; no database query (HST-020) |
| `mcptasks-ready` | `ready` | `/health/ready` | database reachable recently (in broker mode also: signal broker reachable and subscribed), instance active, not fenced, not draining (HST-021) |
| `mcptasks-startup` | `startup` | `/health/startup` | startup checks passed and the instance row was inserted; stays healthy (HST-022) |

```csharp
app.MapHealthChecks("/health/live", new() { Predicate = check => check.Tags.Contains("live") });
// likewise "/health/ready" with "ready" and "/health/startup" with "startup"
```

## Startup order

1. Invalid options (including no provider) fail the host start with `OptionsValidationException`.
2. In `IHostedLifecycleService.StartingAsync`, before any hosted service's `StartAsync`: Protocol's
   filter check (HST-002), and Hosting's checks in this order: request protection (unencrypted warning
   HST-043, or key ring HST-014 with the Data Protection protector), shared-owner warning (HST-044), shutdown timeout
   warning (HST-015), schema version (HST-022), provider checks (HST-023). A failure throws
   `InvalidOperationException` (a database error propagates as thrown).
3. `StartAsync`: the `prestop` listener, then ControlPlane, which registers the instance. On stop,
   in reverse order: ControlPlane drains, then the listener ends.

## Request protector: how Protocol gets it

Protocol resolves the **optional service `McpTasks.Durable.Hosting.Contracts.IMcpTaskRequestProtector`** from
DI with `GetService` (never `GetRequiredService`): it is null when no protector is in use, and then the
request is stored as plain JSON. Hosting registers it (`TryAddSingleton` with a factory that returns null
unless `UseDataProtection()` was called), so a host registration before or after wins. No other type is
needed. The library must not call `AddDataProtection()`; the Data Protection protector is internal to Hosting.
Format of the stored request is Protocol's (`tool_version`, DD-12).

## Signal broker: how other modules detect broker mode

Resolve the **optional service `McpTasks.Durable.Hosting.Contracts.IMcpTaskSignalBroker`** from DI with
`GetService` (never `GetRequiredService`), or take it as a constructor parameter `IMcpTaskSignalBroker? broker = null`.
Non-null means broker mode: the broker replaces polling between instances and the leader runs
scheduled (DD-14, DD-15). Null means polling mode: the instance loop polls the database, with the idle
back-off (DD-15). Hosting registers nothing for it (no default, no
flag), so the host's or broker package's registration is the only one; resolution never blocks. The
broker is optional with every provider (PostgreSQL and SQL Server/Azure SQL); Hosting has no startup
check for it.

## Provider selection (internal)

`DurableTasksOptions.StorageProviderFactory` (internal,
`Func<IServiceProvider, ITaskStorageProvider>?`) is how a provider package registers itself. Its
public extension, `UsePostgreSql(this DurableTasksOptions, string connectionString)` or
`UseSqlServer(…)`, returns the options and only sets the factory (HST-004, PG-010,
SQL-012). The
delegate of `WithDurableTasks` runs when the options are first resolved, so the extension cannot
register services. The library registers `ITaskStorageProvider` as a singleton from the factory,
unless one is already registered. Options validation requires the factory, so a unit test with a fake
provider sets it (`o.StorageProviderFactory = _ => fake`).

## What `WithDurableTasks` wires

| Part | From |
|---|---|
| `ITaskStorageProvider` | `StorageProviderFactory` |
| Telemetry | `AddMcpTasksTelemetry()` |
| Storage | `AddMcpTasksStorage()` |
| Execution | `AddMcpTasksExecution()` |
| Task pipeline | `AddMcpTasksProtocol()` on `IMcpServerBuilder` (calls the SDK's `WithTasks`) |
| Allowed origins | Hosting copies `AllowedOrigins` into Protocol's `OriginCheckOptions` |
| Instance state, admission statistics, drain, background services | `AddMcpTasksControlPlane()` |
| Options, default owner resolver, health checks, startup checks, `prestop` listener, `TimeProvider.System` unless registered | Hosting |

A host that calls `WithTasks` as well fails at startup (HST-002): each call adds one SDK
`tools/call` filter to the server options, and more than one is refused (Protocol's check, PRO-014).
