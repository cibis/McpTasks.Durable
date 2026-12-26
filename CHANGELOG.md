# Changelog

All notable changes to the published packages are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the packages use
[Semantic Versioning](https://semver.org/).

## [Unreleased]

### Repository only (no package changes)
- Sample server and Azure scripts: an opt-in scale-to-zero profile for the on-demand developer environment
  (`Start-AzureEnv.ps1 -Profile scale-to-zero`): the app scales to zero replicas while no task runs, waits or is
  queued, and Azure SQL serverless pauses after 15 minutes idle (REF-043 to REF-051, CLD-084 to CLD-092). Cost
  estimates no longer include an environment fee for Consumption environments.

## [1.0.0] - 2026-12-21

### Added
- Traces: one `ActivitySource`, `McpTasks`, with spans for calls, task reads, updates and cancels, claims, task
  execution and its final move, and broker signals (TEL-010, TEL-013 to TEL-017). Spans carry no payloads or user
  identity.
- Options `WriteRateLimitPerSecond`, `WriteRateLimitBurst`, `MaxArgumentsBytes` and `MaxAnswerBytes`
  (HST-051, HST-052).
- Sample server: optional export of metrics and traces to an OTLP endpoint or Azure Monitor, off unless
  configured (REF-041); guide `docs/guides/monitoring.md`.

### Changed
- Broker mode sends far fewer Service Bus messages: wake-ups are limited per tool (one at once, then one for every 500 ms or every 16 announced tasks) and leader messages are collected for 500 ms into one message that lists up to 100 signals (SBR-013 to SBR-017). Upgrade all instances together: an older instance cannot read the merged leader message.
- Broker mode: an instance that has tasks of its own polls the database every 30 s and acts on the result, so a
  cancel or an answer whose signal was lost is found within about 35 s (CTL-071).
- A claimed task that its instance never started is returned to the queue instead of failed; a task whose tool ran
  but whose end could not be stored still fails (EXE-039 to EXE-041, STO-060).
- Broker mode: after the broker answers again following an outage, an instance claims queued work at once instead
  of waiting for the next wake-up or the leader's 30-minute safety scan (CTL-054).
- Broker mode: fewer database statements per task under steady load. The leader reads the tools that have a task
  queued for 30 s or more once every 10 s instead of reading each queued task (CTL-063, STO-061); a claim after a
  wake-up is spaced at least 500 ms after the last claim and follows up at once only after a full claim; a claim and
  its follow-ups use one connection (CTL-054). A lost wake-up is found 30 to 40 s after the task was queued.
- The readiness text names the signal broker as a possible cause of an unready instance (HST-021).
- Guides: progress and status messages in getting started, a guide for tools that ask the user a question, a
  provider-neutral guide for server wiring, and the queue settings of the signal broker.
- Release pipeline: a stable version (1.0.0) is accepted as well as a preview (CLD-030, CLD-033).

### Security
- `tasks/update` and `tasks/cancel` are rate limited per owner; `tasks/update` writes only answers that name an
  outstanding input request; stored tool arguments and answers have size limits; an owner identity longer than
  400 characters is refused cleanly.

### Not in this release

The `dotnet new` template package. Kubernetes is not supported. See `docs/known-issues.md`.

## [1.0.0-preview.2] - 2026-12-13

Five packages: the four of 1.0.0-preview.1 plus `McpTasks.Durable.AzureServiceBus`.

### Added
- Optional signal broker `IMcpTaskSignalBroker` with `McpTaskWork`, `McpTaskSignal` and `McpTaskSignalKind`
  (HST-045, HST-046, HST-049, HST-050; DD-14):
  - work wake-ups, targeted signals (cancelled, answered, ended) and a leader channel (instance registered,
    task queued);
  - a broker registered in DI switches the instance to broker mode, which replaces polling between instances;
  - optional with PostgreSQL and SQL Server.
- `McpTasks.Durable.AzureServiceBus`: the broker on Azure Service Bus Standard, `AddMcpTasksAzureServiceBus(...)`
  and `AzureServiceBusBrokerOptions`. It uses queue `work` and session queue `signals`, created by
  infrastructure, not at run time.
- Broker mode (DD-15): a scheduled leader (timers instead of the 5 s reaper cycle, 30-minute safety scan) and
  admission statistics computed on demand.
- Polling mode: idle back-off of the instance loop from 500 ms to 5 s while the instance owns no task (CTL-069).
- PostgreSQL and SQL Server: a task's stored times stay in order (created, claimed, ended) and its queued and run
  durations are never negative, also for rows an older version stored out of order (PG-014, SQL-017).
- Conformance: `DurableTasksFixture.ConfigureServices` hook for extra services such as a broker (CNF-014).

### Not yet validated on Azure
Preview status: these have not been tested in Azure and should be checked before production use (`docs/known-issues.md`):
queue-depth scaling of the replicas (off by default), Microsoft Entra ID as the identity provider, failover and
restart under load, a Service Bus leader take-over under failure, and long soak runs.

### Security
- Transitive pins `Microsoft.Bcl.Cryptography` 10.0.16, `System.Security.Cryptography.Pkcs` 10.0.13 and
  `System.Text.Json` 10.0.16 (GHSA-jhxf-6qff-p2jg). They flow into the declared dependencies of
  `McpTasks.Durable.SqlServer` and `McpTasks.Conformance`, so restoring 1.0.0-preview.2 raises no NuGet audit
  warning.
- **1.0.0-preview.1 is affected.** Its `McpTasks.Durable.SqlServer` and `McpTasks.Conformance` packages resolve
  `Microsoft.Bcl.Cryptography` 10.0.2, which NuGet audit flags. Upgrade to 1.0.0-preview.2, or add direct
  references to the three packages above at those versions in your own project.

## [1.0.0-preview.1] - 2026-12-07

The first release. Four packages: `McpTasks.Durable`,
`McpTasks.Durable.PostgreSql`, `McpTasks.Durable.SqlServer` and
`McpTasks.Conformance`. The `dotnet new` template package (`McpTasks.Templates`) is not part of it and
follows in a later preview.

### Added
- `IMcpTaskRequestProtector`, an optional interface that protects the stored request, and
  `DurableTasksOptions.UseDataProtection()` for the ready-made one on ASP.NET Core Data Protection (DD-12).
  Without a protector the request is stored as plain JSON and the server logs one warning at start; the library
  does not call `AddDataProtection()`, and the key ring check applies only with the Data Protection protector.
  Switching between the two needs the queue drained first.
- Owner options `DurableTasksOptions.OwnerBy(claimType)` and `OwnerShared(name)` (DD-12).
- Conformance suite: external-database mode for the SQL Server fixture. With
  `MCPTASKS_SQLSERVER_CONNECTION` set, the suite runs against one existing empty database (for example Azure
  SQL Database), starts no container and never creates or drops a database; it resets the given database
  per test class and runs the classes one at a time (CNF-011..013). Unset, nothing changes. Adds the
  `Microsoft.Data.SqlClient` driver as a package reference of `McpTasks.Conformance`.
- Repository structure, architecture v1.4, module specs and contracts.
- Public enums `TaskTerminalStatus` and `TaskTerminalReason`.
- `WithDurableTasks` and `DurableTasksOptions` (binds from section `Tasks`; startup validation).
  `WithDurableTasks` registers the task pipeline, storage, execution, the background services,
  telemetry and the health checks `mcptasks-live` (tag `live`), `mcptasks-ready` (`ready`) and
  `mcptasks-startup` (`startup`). Startup fails without a provider, on a missing or older schema, on a
  failed provider check, or, with `UseDataProtection()` outside Development, on the default Data Protection key ring.
- `McpTaskOwner`, `IMcpTaskOwnerResolver`, `IMcpTaskTerminalCallback` and `TerminalTaskContext`.
- The default owner resolver (token issuer and subject; other requests are refused).
- `RunDurableTasksCommandAsync(args)` on `IHost`: the server commands `migrate` and `prestop`.
- `DurableTasksOptions.TerminationGracePeriodSeconds` (default 30), the source of the drain deadline,
  `PreStopDelaySeconds` (default 15) and `PreStopEndpoint`.
- PostgreSQL provider (PostgreSQL 14+): `UsePostgreSql(connectionString)` and
  `UsePostgreSql(connectionString, controlConnectionString)` on `DurableTasksOptions`, the schema
  (version 1) applied by `migrate`, and storage diagnostics.
- SQL Server provider (SQL Server 2019+, Azure SQL Database, Azure SQL Managed Instance):
  `UseSqlServer(connectionString)` on `DurableTasksOptions`, the schema (version 1) applied by
  `migrate`, startup checks and storage diagnostics. Verified on SQL Server 2019 and 2022 and, in
  December 2026, on Azure SQL Database (provider tests, conformance suite and system tests); Azure SQL
  Managed Instance is not verified.
- Server-chosen `pollInterval`: queued tasks are advised 5–30 s from the estimated wait, or from the
  queue depth while the wait is unknown, spread so that clients do not poll in step.
- `DurableTasksOptions.AllowedOrigins` (empty by default, bound as `Tasks__AllowedOrigins__0`, …):
  the MCP endpoint answers 403 to a request whose `Origin` header is not allowed, and none is allowed
  by default. An entry that is not `scheme://host[:port]` stops startup. Requests without `Origin`
  are unaffected.
- A tool's input request that the client did not declare support for is not sent; the tool's call
  throws `InvalidOperationException`.
- The terminal-task callback also runs for tasks the leader ends (lost instance, fence, drain, TTL),
  at most 16 of those at once.
- A task failed for `ttl` stays readable for one more TTL.
- A final result that cannot be stored is retried for a bounded time, then the task fails as
  `tool_error`; a claimed task that its instance is not running is ended the same way.
- Every `failed` task has a status message; where none is stored, a fixed text for its reason.
- A tool result over the size limit is not stored: the task ends `completed` with a tool error that
  asks for a link instead.
- Once a task is stored, `tools/call` succeeds even if the task cannot be read back.
- `tasks/update` checks each answer against its input request and refuses an invalid one with
  `-32602`, leaving the question open.
- `subscriptions/listen` with `taskIds` from a client without the tasks extension is refused with
  `-32021`.
- A request that carries a 2026-07-28 `_meta` but a missing or older `MCP-Protocol-Version` header is
  refused with HTTP 400 and `-32020`.
- The provider packages depend on the exact core version they were built with, and on the database
  driver only (`Npgsql`, `Microsoft.Data.SqlClient`).
- `McpTasks.Conformance`: the conformance suite with `McpTaskStoreFixture`, `DurableTasksFixture`,
  `PostgreSqlDurableTasksFixture`, `SqlServerDurableTasksFixture` (SQL Server in a container,
  default image `mcr.microsoft.com/mssql/server:2022-latest`) and three test classes (single
  instance, cross-instance, McpTasks only).

### Repository tooling (not part of the packages)

- Sample servers: `McpTasks.Sample.Server` (tools `work`, `ask`, `fail`, `big`, `sleep`) and
  `McpTasks.Sample.Authenticated` (JWT bearer validation against any OpenID Connect authority, owner from
  issuer and subject); optional Azure Key Vault wrapping of the Data Protection key ring.
- Docker Compose deployments for both providers (two instances, migrate job, Toxiproxy) and a Keycloak
  profile for local sign-in tests; the runtime board (`samples/McpTasks.RuntimeBoard`), a read-only live
  view of instances and tasks for PostgreSQL and SQL Server / Azure SQL.
- Azure (Azure SQL, Container Apps, Key Vault; Microsoft Entra ID is the only identity provider there):
  Bicep, scripts and GitHub workflows for a fast and a full test tier with a cost guard, on-demand
  developer environments (`Start-AzureEnv.ps1`, `Stop-AzureEnv.ps1`, `Show-AzureEnv.ps1`, optional board
  with `-WithBoard`), the NuGet release pipeline (tag, approval, trusted publishing) and credential scanning.
  The GitHub workflows have
  not run yet. Automatic triggers: the short checks on pull requests (`pr.yml`), the tag-triggered release, the
  hourly sweeper of expired Azure resource groups; the authentication tests and the Azure tiers are
  started by hand.
- Test tooling: fast subset `eng/test-fast.ps1` (about 9 minutes), system tests (chaos and load; on Azure
  LT-L3 and CH-15), authenticated sample tests (115 with a local issuer and a real Keycloak) and the optional
  Inspector end-to-end tools (`eng/inspector-e2e`, local and `-Target azure`).
- Guides for PostgreSQL, SQL Server, authentication and data protection.

### Not in this release

The template package, tracing spans (TEL-010),
and most of the scenarios of the load and soak matrix. Kubernetes is not supported. See `docs/known-issues.md`.
