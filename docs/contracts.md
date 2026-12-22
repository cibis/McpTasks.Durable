# Cross-module contracts — registry

A **contract** is anything one module exposes for another module (or for users) to depend on.
Every contract has **exactly one owner module**. Only a session scoped to the owner may change it
(enforced by `.claude/hooks/scope.mjs`). Everyone else files a change request in
[`change-requests/`](change-requests/README.md).

Contracts live in the owner's `Contracts/` folder. Each `Contracts/README.md`
describes the contract in prose (the owner updates this table when a contract changes).

## Rules

1. A module may use another module's `Contracts/` and nothing else from it.
2. Contracts are small: interfaces, records, enums, constants. No behaviour beyond trivial guards.
3. Contract types are `internal` (visible to providers, unit tests and provider tests through
   `InternalsVisibleTo`) unless they are part of the public API, which only Hosting declares.
4. Changing a contract means: update `Contracts/`, update the owner's spec, note consumers in the
   change, and keep consumers compiling (or coordinate their change requests).

## Registry

| Contract (proposed name) | Owner | Location | Consumers | Spec |
|---|---|---|---|---|
| Public API: `DurableTasksOptions`, `WithDurableTasks`, `IMcpTaskOwnerResolver`, `IMcpTaskRequestProtector` (optional; protocol reads it from DI, null when none), options `UseDataProtection()`, `OwnerBy`, `OwnerShared`, `IMcpTaskTerminalCallback`, `McpTaskOwner`, `TerminalTaskContext`, `TaskTerminalStatus`, `TaskTerminalReason`; server command entry point `RunDurableTasksCommandAsync` (`migrate`, `prestop`); health check names and tags (`live`, `ready`, `startup`) | hosting | `Hosting/Contracts/`, `PublicAPI.*.txt` | users, all modules, conformance, reference | HST (protector, owner options: HST-040…044) |
| Signal broker: `IMcpTaskSignalBroker` (optional with PostgreSQL and SQL Server/Azure SQL; one registered in DI switches to broker mode; other modules detect it with `GetService<IMcpTaskSignalBroker>()`, null = polling; leader channel `SendToLeaderAsync` / `SubscribeLeaderAsync`, one receiving subscriber per deployment, HST-049, HST-050), `McpTaskWork`, `McpTaskSignal` (with `ToolName`, `ExpiresAt` for `TaskQueued`), `McpTaskSignalKind` (`Cancelled`, `Answered`, `Ended`; leader channel `InstanceRegistered`, `TaskQueued`) | hosting | `Hosting/Contracts/`, `PublicAPI.*.txt` | servicebus (implement), control-plane (coordinator, signal publisher, leader), protocol (via control-plane), conformance, tests (fake broker) | HST-045…050 |
| Provider selection: `DurableTasksOptions.StorageProviderFactory` (internal), set by `o.UsePostgreSql(…)` / `o.UseSqlServer(…)` | hosting | `Hosting/Contracts/` | postgresql, sqlserver (set) | HST-004 |
| Provider contract: `ITaskStorageProvider` (dialect, connection planes, synchronous heartbeat open and operation 5, database-clock expression, control-connection limits, startup checks, schema version, schema apply, diagnostics) | storage | `Storage/Contracts/` | postgresql, sqlserver (implement); control-plane (connections, synchronous heartbeat); hosting (startup checks, schema version, `migrate` command); telemetry (diagnostics) | STO-030…037, STO-043, STO-044, STO-046 |
| Provider public API: `o.UsePostgreSql(connectionString)` and `o.UsePostgreSql(connectionString, controlConnectionString)` | postgresql | `McpTasks.Durable.PostgreSql/` package root, `PublicAPI.*.txt` | users, reference | HST-004, PG-007, PG-010 |
| Provider public API: `o.UseSqlServer(connectionString)` | sqlserver | `McpTasks.Durable.SqlServer/` package root, `PublicAPI.*.txt` | users, reference | HST-004, SQL-012 |
| Broker public API: `services.AddMcpTasksAzureServiceBus(fullyQualifiedNamespace, credential[, configure])`, `services.AddMcpTasksAzureServiceBus(connectionString[, configure])`, `AzureServiceBusBrokerOptions` (`WorkQueueName`, `SignalQueueName`); the Service Bus entities and their settings (the `signals` queue also carries the fixed leader session `leader`; its TTL at least 10 min) | servicebus | `McpTasks.Durable.AzureServiceBus/` package root, `PublicAPI.*.txt`; entity settings in `docs/specs/servicebus.md` SBR-008 | users, reference, cloud (Bicep creates the entities) | HST-046, SBR-001, SBR-008, SBR-010 |
| Dialect: `ITaskDialect` — the thirteen guarantee statements | storage | `Storage/Contracts/` | postgresql, sqlserver (implement); protocol, execution, control-plane (call) | STO-030, STO-038, STO-039, STO-047, STO-050 |
| Task vocabulary: `ActiveTaskStatus`, instance enums, `StoredValues`, `StorageIds`, row records (`ActiveTaskRow`, `FinishedTaskRow`, `InputRequestRow`, `InstanceRow`, `ClaimedTask`, `QueueStatistics`), dialect inputs and outcomes (including `SweepResult`, `ReapedTask`) | storage | `Storage/Contracts/` | all core modules, providers | STO-001…005, STO-047, STO-050, STO-055 |
| Task read path: `ITaskReader` (active → finished, owner filter, finished-task cache), `TaskSnapshot` types, `OutstandingInputRequest`, `FailedStatusMessages` (status message of a failed task that stored none) | storage | `Storage/Contracts/` | protocol | STO-014…025, STO-051 |
| Shared statements: `ITaskStatements`, `EndedTaskSummary` (also part of `ReapedTask`: providers fill it, control-plane reads it) | storage | `Storage/Contracts/` | execution, protocol, postgresql, sqlserver, control-plane | STO-017…019, STO-024, STO-027, STO-049, STO-050, STO-060 |
| Shared control statements: `IControlStatements` (register instance, mark instance dead, leader check, cleaner delete, cleaner backlog count; scheduled-leader reads: live instances, unfinished tasks by page and by id, earliest `delete_after`, tools of the tasks queued for a given time, with `InstanceLease`, `LiveInstances`, `UnfinishedTask`, `UnfinishedTasksPage`, `EarliestDeleteAfter`, `StaleQueuedTools`) | storage | `Storage/Contracts/` | control-plane, tests | STO-034, STO-040…043, STO-045, STO-046, STO-048, STO-049, STO-056…059, STO-061 |
| Storage registration: `AddMcpTasksStorage` | storage | `Storage/Contracts/` | hosting, tests | HST-001 |
| Execution: `ITaskExecutor` (start claimed task, deliver answer, cancel-and-fail-all, fail abandoned task) | execution | `Execution/Contracts/` | control-plane, protocol | EXE |
| Terminal callback for the reaper's moves: `ITerminalNotifier` (hand over a `ReapedTask`) | execution | `Execution/Contracts/` | control-plane | EXE-035, EXE-036, HST-031, STO-050 |
| Cancellation registry: `ICancellationRegistry`, `CancellationRegistryEntry` (entries with creation time, cancel, cancel-all) | execution | `Execution/Contracts/` | control-plane, protocol | EXE-002…004, EXE-006 |
| Slots: `ISlotAccounting` (free running/waiting slots, answers waiting for slot) | execution | `Execution/Contracts/` | control-plane, telemetry | EXE-010…011 |
| Tool invocation: `ITaskToolInvoker` (run the tool of a claimed task, return a `ToolOutcome`) | execution | `Execution/Contracts/` | protocol (implements) | EXE-001, EXE-031, EXE-032 |
| Task input: `ITaskInput` (per run: store an input request, return the delivered answer or none) | execution | `Execution/Contracts/` | protocol (calls) | EXE-020…027 |
| Execution registration: `AddMcpTasksExecution` | execution | `Execution/Contracts/` | hosting, tests | HST-001 |
| Instance state: `IInstanceState` (instance id, active, fenced, draining, leader, last heartbeat start, heartbeat thread tick, db last reachable, self-fence deadline, fence token) | control-plane | `ControlPlane/Contracts/` | hosting (health), protocol (refuse when fenced), execution (fence deadline) | CTL-010…016, CTL-055, CTL-070 |
| Admission statistics: `IAdmissionStatisticsSource` (latest `QueueStatistics` + age; broker mode: a stale read asks for a refresh) | control-plane | `ControlPlane/Contracts/` | protocol, telemetry (gauges) | CTL-028, CTL-068 |
| Drain control: `IDrainControl` (begin drain, deadline, completion) | control-plane | `ControlPlane/Contracts/` | hosting (preStop entry point) | CTL-040…045 |
| Tool catalog: `ITaskToolCatalog` (names of the tools this instance can run) | control-plane | `ControlPlane/Contracts/` | protocol (implements) | CTL-024 |
| Signal publisher: `ISignalPublisher` (`IsEnabled`; `AnnounceWorkAsync(toolName)`; `NotifyAsync(instanceId, McpTaskSignal)`, throws when not accepted; `SendToLeaderAsync(McpTaskSignal)` on the leader channel; `TaskEnqueued()` in-memory nudge, both modes; disabled no-op without a broker) | control-plane | `ControlPlane/Contracts/` | protocol (enqueue: announce, `TaskQueued`, nudge; cancel, answer), control-plane leader | CTL-051, CTL-067 |
| ControlPlane registration: `AddMcpTasksControlPlane` | control-plane | `ControlPlane/Contracts/` | hosting, tests | HST-001 |
| Wire contract: replies of the four methods, what a creation reply guarantees, task fields, status mapping, expiry, error codes, retryable error data `{ reason, retryAfterSeconds }`, refusal reasons and how refusals appear in the log, the retryable `signal_failed` error of broker mode, which input requests a client gets, which answers are rejected, `subscriptions/listen` with task IDs, the `Origin` check, `pollInterval` policy, what a replayed tool sees | protocol | `Protocol/Contracts/README.md` (documentation contract) | clients, conformance, system tests, reference | PRO |
| Protocol registration: `AddMcpTasksProtocol` | protocol | `Protocol/Contracts/` | hosting, tests | HST-001 |
| Allowed origins: `OriginCheckOptions` | protocol | `Protocol/Contracts/` | hosting (fills it), tests | PRO-060 |
| Telemetry: `McpTasksTelemetry` (meter/activity source, instrument names, attribute keys and values), `IMcpTasksMetrics`, `IMcpTasksTracing` | telemetry | `Telemetry/Contracts/` | all modules (record) | TEL (restart causes: TEL-012) |
| Telemetry registration: `AddMcpTasksTelemetry` | telemetry | `Telemetry/Contracts/` | hosting, tests | HST-001, TEL-001, TEL-007, TEL-008, TEL-011 |
| Database schema (logical) | storage | `docs/specs/storage.md` | postgresql, sqlserver (scripts) | STO-001…007 |
| Conformance fixture API: `McpTaskStoreFixture`, `DurableTasksFixture` (with its per-instance `ConfigureServices` hook, CNF-014), container fixtures, `ConformanceCaller`, `ConformanceInstance`, base test classes | conformance | `src/McpTasks.Conformance/Contracts/` | provider test projects, external store authors | CNF |
| External database for the SQL Server tests: env `MCPTASKS_SQLSERVER_CONNECTION` (one existing empty database; no container, no database created or dropped; reset per class) | conformance | `docs/specs/conformance.md` CNF-011…013, `src/McpTasks.Conformance/Contracts/README.md` | tests (provider tests follow the same semantics), cloud (sets it) | CNF-011…013 |
| Azure test groups: `azure-groups.json` (`groups`, `ownServer`) and the trait `Server=Own` | tests | `tests/McpTasks.Durable.SqlServer.Tests/`, `tests/CLAUDE.md` | cloud (matrix, filters) | CLD-018 |
| Azure system-test environment: `MCPTASKS_SYSTEM_TARGET=azure`, `MCPTASKS_AZURE_RESOURCE_GROUP`, `MCPTASKS_AZURE_APP_NAME`, `MCPTASKS_AZURE_BASE_URL`, `MCPTASKS_SQLSERVER_CONNECTION`; resource tags and naming | cloud | `docs/specs/cloud.md` CLD-025, `deploy/azure/` | system-tests (Azure driver), `.github/workflows/` | CLD-025 |
| Authenticated sample: configuration keys `Authentication:Authority`, `Authentication:Audience`, `Authentication:ResourceUrl`, `Authentication:RequireHttpsMetadata`, `Authentication:ClockSkewSeconds`, `Authentication:AllowedOrigins`; the 401 challenge, the protected-resource metadata endpoint, the tools `sleep` and `whoami` | reference | `docs/specs/reference.md` REF-015..REF-025, `samples/McpTasks.Sample.Authenticated/README.md` | system-tests (`tests/McpTasks.AuthenticatedSample.Tests`) | REF-015..REF-025 |
| Key ring protection settings of both samples: `Sample:DataProtection:KeyVaultKeyId`, `Sample:DataProtection:ManagedIdentityClientId` (env form `Sample__DataProtection__...`) | reference | `docs/specs/reference.md` REF-026..REF-028, the sample READMEs | cloud (Bicep and scripts set them), system-tests | REF-026..REF-028, CLD-040 |
| Template parameters (deferred: the template package is not published yet) | reference | `src/McpTasks.Templates/content/…/.template.config/` | users | REF-001 |
| System under test: sample server configuration, endpoints, tools, log events, metrics JSON; Compose services, ports and variables | reference | `samples/McpTasks.Sample.Server/README.md`, `deploy/compose/README.md` (documentation contract) | system tests | REF-002, REF-003, REF-008…013 |

## Who uses whose contracts

| Module | Uses contracts of |
|---|---|
| hosting | storage (provider name, schema version and apply, startup checks, registration), execution (registration), protocol (registration, allowed origins), control-plane (instance state, drain, registration), telemetry (registration) |
| protocol | hosting (public types), storage (dialect, reader, shared statements), control-plane (instance state, admission statistics, tool catalog, signal publisher), execution (deliver answer, cancel a local run), telemetry |
| execution | hosting (public enums, terminal callback), storage (dialect, shared statements), control-plane (instance state: fence deadline), telemetry |
| control-plane | storage (dialect, connections), execution (executor, registry, slots, terminal notifier), telemetry |
| storage | hosting (public enums), telemetry |
| telemetry | storage (diagnostics), hosting (options: instance labels) |
| postgresql, sqlserver | storage (provider contract), hosting (options extension) |
| conformance, tests | public API, `Contracts/` folders, specs |
| cloud | the external-database contract (conformance, tests), the sample server's configuration (reference); owns the Azure environment contract (system-tests) |

Execution and control-plane use each other's contracts; that is fine because contracts are
interfaces in the same assembly. **Implementations never reference another module's
implementation.** Contract folders depend only on Storage's task vocabulary, Hosting's public
enums and BCL types; the one exception is the provider factory on `DurableTasksOptions`, which
names `ITaskStorageProvider`.
