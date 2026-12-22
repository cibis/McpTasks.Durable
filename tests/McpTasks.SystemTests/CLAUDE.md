# System tests (`system-tests`) — black-box

Chaos and load tests that start real processes (the sample server, the databases, Toxiproxy) and
talk MCP over HTTP. They reference no library project. Overview: `README.md` in this folder.

## Read for a task
- The scenario: `docs/architecture/13-test-matrix.md` (CH-nn / LT-Ln rows are the spec).
- Guarantees with numbers (latencies, timeouts): `docs/architecture/10-timing-and-defaults.md`.
- Wire behaviour to assert: `src/McpTasks.Durable/Protocol/Contracts/README.md`.
- Metrics to assert on (load tests): `docs/architecture/12-observability.md`.
- Environments: `deploy/compose/README.md`, `deploy/azure/SETUP.md` (Azure target). Sample server configuration:
  `samples/McpTasks.Sample.Server/README.md`.
- Workflow: `spec-to-tests` skill.

## Conventions
- One class per scenario: `CH03_Crash`, `LT_L2_DatabaseSaturation`.
- Traits: `Category=System`, `Scenario=CH-03`, and `Req=` for every spec row asserted.
- Every scenario runs on both providers (parameterised by Compose profile).
- Pass criteria come verbatim from the matrix; a criterion you cannot measure is a change request
  to `repo` (matrix) or `telemetry` (missing metric).

## Layout
`Chaos/` (CH-03, CH-04, CH-06, CH-15) · `Load/` (LT-L2, LT-L3) · `Infrastructure/` deployment drivers, Toxiproxy, MCP client ·
`Unit/` harness unit tests (`AzureDriverTests`, `BacklogReadRateTests`, `ScenarioLimitsTests`).

## Targets: Compose (default) and Azure
`Deployment` is the driver contract (start, stop, kill, pause, instance list, database rows, logs on Compose).
`ComposeDeployment` is the Docker Compose implementation; `AzureDeployment` runs the sample server on
Azure Container Apps and shells out to the Azure CLI through `AzureCli` and the one process interface
`IProcessRunner` (fakes in unit tests). The target is chosen by `SystemTarget` (`Infrastructure/SystemTarget.cs`).

Select with `MCPTASKS_SYSTEM_TARGET`: unset or `compose` is the Compose target, `azure` is the Azure target.
Variables of the contract (docs/specs/cloud.md CLD-025; the cloud module owns the names):

| Variable | Meaning |
|---|---|
| `MCPTASKS_SYSTEM_TARGET` | `azure` selects the Azure target |
| `MCPTASKS_AZURE_RESOURCE_GROUP`, `MCPTASKS_AZURE_APP_NAME` | The Container App the `az containerapp` commands address |
| `MCPTASKS_AZURE_BASE_URL` | The app's HTTPS URL; both `App1` and `App2` are this URL (a call lands on any replica) |
| `MCPTASKS_SQLSERVER_CONNECTION` | Admin connection string of the run's `system` database; read with SqlClient, never on a command line or in a log (a secret) |

**Evidence on Azure is the task database only.** No check, precondition, wait or capability reads a server log of the
Azure target: `AzureCli` has no log command, `AzureDeployment.LogsAsync` throws and the capability `ServerLogs` is
never available there, so a scenario that judges from log lines skips with that reason. A claim of a running Azure
scenario is judged from the database where the rows show it; otherwise the report says once
`not checked on Azure: <claim>`, which is not a check and not a pass.

Azure mapping: `app1`/`app2`/extra replicas are the replicas of the app in order of appearance (`ReplicaMap`); an
instance row belongs to a replica when its `name` label is the replica name (REF-002). Creating a
deployment applies the scenario's `Tasks__*` settings with `az containerapp update --set-env-vars`, restarts the
revision, waits for one fresh registered replica and deletes the rows of the three task tables; disposing removes
the settings. `az containerapp replica` has no stop or kill, so stopping ONE replica is scale-in by one
(`AzureCli.StopOneReplicaAsync`, graceful, the platform picks the replica); it is implemented and unit tested, but
scale-in by one replica cannot be provoked from the CLI, so no scenario can use it. A scale change creates a new
revision that replaces every replica, and the restart signal reaches the replicas with a delay.
`docker`-only helpers (`ExecAsync`, `ContainerAddressAsync`, kill, pause) throw `NotSupportedException` naming the
capability.

Every scenario starts with `SystemTarget.RequireSupported("<id>", provider)`: on Azure it dynamically skips (xUnit v3
`Assert.Skip`) with a reason naming the missing driver capability. On Azure only the SQL Server rows run.

On Windows `AzureCli.Executable` is the FULL path of `az.cmd` found on PATH (cached; bare name only if not found):
a batch file started by bare name through CreateProcess prints "Failed to load python executable." on stdout, exit 1.
A failed command shows the first stdout line when stderr is empty. The scenarios share ONE app, so
`AzureScenarioGate` (one process-wide semaphore, taken in `AzureDeployment.CreateAsync`, released in `DisposeAsync`)
serialises them; plain `dotnet test` is safe. `docker` is an exe and needs no resolution.

Robustness: `AzureCli.RunAsync` retries READ-ONLY commands (show, list;
never update, restart, scale) 3 attempts with 2 s then 5 s pauses (injectable delay) when the error holds a network
marker (Connection aborted, ConnectionResetError, Connection reset, timed out, Temporary failure, ServiceUnavailable,
TooManyRequests); each retry is logged, redacted. After the restart `PrepareAsync` calls `AzureCli.WaitForReplicasAsync`:
exactly the requested replica count, all of the CURRENT latest revision (replica name starts with the revision name),
up to 8 minutes (old replicas drain for the 330 s grace period; two live replicas double per-instance rate limits).

### Azure gaps
| Scenario | Missing capability | Work needed |
|---|---|---|
| CH-03 crash | `ReplicaKill`: no abrupt end of one chosen replica (scale-in/restart send SIGTERM and the instance drains, no `instance_dead`; exec cannot kill PID 1). `ServerLogs`: judges from tool log lines | A revision with `terminationGracePeriodSeconds` 1 so that scale-in is a crash, plus choosing which replica goes (or a scenario variant that is indifferent to it); criteria judged from database rows |
| CH-04 pause | `ReplicaPause`, `StatementLog` (no freeze of a replica; no per-instance statement log on Azure SQL), `ServerLogs` | A freeze (`SIGSTOP` through exec, if the image allows), an Extended Events session or a proxy in front of Azure SQL; criteria judged from database rows |
| CH-06 outage 30/60 s | `DatabaseOutage`, `ReplicaMetrics` (firewall rule does not cut open sessions, `az sql db failover` lasts seconds; no per-replica `/sample/metrics` through the ingress), `ServerLogs` | Toggle the SQL firewall rule plus session kill, or a failover held longer; per-replica metrics (exporter or a query per replica); criteria judged from database rows |
| LT-L2 saturation | `DatabaseCpuLimit`, `DatabaseLoad`, `ReplicaMetrics` | A lower DTU tier for the run, a load-client job competing inside the region, per-replica metrics |
| CH-15 | none: judged from the database; the runs of the tool body are reported as not checked | none |
| every scenario, PostgreSQL rows | Azure runs SQL Server only | none (PostgreSQL rows run locally only) |

Runs on Azure when the variables are set: LT-L3 and CH-15 (SQL Server rows).
Pass criteria are not changed for Azure; the tests are scaled down to the S1 database (90 concurrent requests), the
tier is not raised. The target provides the numbers (`SystemTarget.Limits`, `Infrastructure/ScenarioLimits.cs`):
- CH-15 runs with 3 instances (not 6), 500 tasks, 8 creating callers per stream and `Tasks__MaxConcurrentTasks=8`
  on Azure (arithmetic in `ScenarioLimits.Azure`: about 54 concurrent requests); the report line says so.
  Compose runs 6 instances, 6000 tasks and 64 callers.
- LT-L3's rate limit is per owner per instance (PRO-011) and both addresses are one ingress URL on Azure, so the
  accepted-polls allowance is multiplied by the replica count (`RateLimitFactor`: Compose 1, Azure 2); the factor is
  printed. The backlog seed and the slots come from the target: Compose 18 000 and 10 slots per
  instance; Azure 15 000 (the cap) and 6 slots (`BacklogSeed`, `BacklogSlots`), so that at least 10 000 tasks stay
  queued at the end of the window (arithmetic in `ScenarioLimits.Azure`). The report shows the measured drain and a
  note on Azure. Seeding callers: 16 on Azure, 32 on Compose.
  Only the first 10 000 seeded tasks have a polling client (`PollingClientCount`, one per task, spread over 200 owners);
  the rest is margin nobody polls (15 000 clients at about 30 s are about 500/s by construction). The read-rate check is the mean
  over the window (compliant reads plus the aggressive client's accepted reads, below 500/s; window from 120 s after the
  last creation; `BacklogReadRate.Passes`, unit tested); the highest 10-s mean, the per-second maximum and the number of
  pollers are reported, not judged.
- CH-15 on Azure is judged from the database: every created task has exactly one finished row and one stored
  instance, status completed, at least two distinct instances, per-instance counts reported. Report lines
  `not checked on Azure: no task's tool ran more than once` and
  `not checked on Azure: the stored instance of each task is the one that ran its tool` (the rows hold one owner per
  task, not the runs of the tool body). Compose judges from the `tool_started` lines (`Deployment.LogsAsync`,
  6 instances, 6000 tasks).

### Unit tests of the driver
`Unit/AzureDriverTests.cs` (the other `Unit/` classes follow the same tagging): exact `az` argument lines, target selection, skip reasons, no secret in a command line,
log line or error. Tag `Category=Unit` (not `System`), `Req=CLD-025`. They need no Docker or Azure:
`dotnet test --project tests/McpTasks.SystemTests --filter-trait "Category=Unit"`. The `Category=Unit` tests of this
project run in `eng/test-fast.ps1` (step "system-test harness unit tests"); the scenarios do not.

### Workflow call
`.github/workflows/azure.yml` runs `dotnet test --project tests/McpTasks.SystemTests --filter-trait "Category=System"`:
this project honours it (traits unchanged; PostgreSQL rows and unsupported scenarios show as skipped, not failed).
