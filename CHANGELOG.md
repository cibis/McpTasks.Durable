# Changelog

All notable changes to the published packages are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the packages use
[Semantic Versioning](https://semver.org/).

## [Unreleased]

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
  hourly sweeper of expired Azure resource groups and an optional nightly run (`AZURE_NIGHTLY`, off by
  default); the authentication tests and the Azure tiers are started by hand.
- Test tooling: fast subset `eng/test-fast.ps1` (about 9 minutes), system tests (chaos and load; on Azure
  LT-L3 and CH-15), authenticated sample tests (106 with a local issuer and a real Keycloak) and the optional
  Inspector end-to-end tools (`eng/inspector-e2e`, local and `-Target azure`).
- Guides for PostgreSQL, SQL Server, authentication and data protection.

### Not in this release

The template package, tracing spans (TEL-010),
and most of the scenarios of the load and soak matrix. Kubernetes is not supported. See `docs/known-issues.md`.
