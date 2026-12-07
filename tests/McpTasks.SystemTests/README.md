# System tests

Black-box tests that run the sample server (`samples/McpTasks.Sample.Server`) as real processes
and talk to it over MCP/HTTP only. Each test runs on PostgreSQL and on SQL Server.

| Folder | Covers | Source of truth |
|---|---|---|
| `Chaos/` | Scenarios 1–16 (cancel, answer, crash, pause, outage, partition, rollout, scale-in, admission, …) | `docs/architecture/13-test-matrix.md` §13.1 |
| `Load/` | L1–L8 (envelope, saturation, backlog polling, soak, answer burst, admission accuracy, cleaner, connections) | `docs/architecture/13-test-matrix.md` §13.2 |

Environments:

- **Local:** `deploy/compose` with the `postgres` or `sqlserver` profile; Toxiproxy for partitions.
- **Azure:** `MCPTASKS_SYSTEM_TARGET=azure` runs the SQL Server rows of LT-L3 and CH-15 against the sample server on Azure Container Apps with an Azure SQL S1 database (13 of 16 cases skip with named gaps; `CLAUDE.md`, "Azure gaps"). On Azure the task database is the only evidence: no server log is read, and what the rows cannot show is reported as `not checked on Azure: <claim>`. Started by hand (`deploy/azure/SETUP.md` section 20) or by the manual workflow `azure.yml`. There is no nightly run.

Naming: one class per scenario, `[Trait("Category", "System")]` plus
`[Trait("Scenario", "CH-03")]` or `[Trait("Scenario", "LT-L2")]`.

## Running

Docker is required. The tests run one at a time; all of them on both providers take well over an hour.
The first start of the `sqlserver` profile needs the SQL Server image (about 1.7 GB).

```bash
dotnet test --project tests/McpTasks.SystemTests --filter-trait "Scenario=CH-03"     # both providers
dotnet test --project tests/McpTasks.SystemTests                       # every system test
dotnet test --filter-not-trait "Category=System"                       # none of them
```

The rows of one provider only, with the built test executable:

```bash
dotnet build tests/McpTasks.SystemTests
artifacts/bin/McpTasks.SystemTests/debug/McpTasks.SystemTests.exe -preEnumerateTheories \
  -method '*CH03*' -displayName '*"sqlserver"*' -showLiveOutput
```

The project passes `--ignore-exit-code 8`, so a filter that matches no system test passes with "Zero
tests ran": check the count.

Implemented: CH-03, CH-04, CH-06, CH-15, and LT-L2 and LT-L3 in reduced form, on the `postgres` and
`sqlserver` profiles. Each class documents how its scenario is set up and, for a load test, what is
reduced. Not run: the SQL Server AG failover of CH-06 (the Compose profile has no availability group).

**Azure target.** `MCPTASKS_SYSTEM_TARGET=azure` (with the variables of `docs/specs/cloud.md` CLD-025) runs the SQL
Server variants against the sample server on Azure Container Apps; scenarios whose driver capability is missing are
skipped with the reason. Azure scenarios run one at a time (one shared app; `AzureScenarioGate`), and on Windows
`az.cmd` is started by its full path from PATH. Unset or `compose` is the behaviour described here. See `CLAUDE.md`, "Targets" and "Azure gaps".

Each run writes `artifacts/system-tests/<scenario>-<provider>/`: `report.txt` (every pass criterion with
the measured values, and a closing note of how the tasks that did not complete ended, with their status
messages), `compose.log`, `app.env` and, for the first deployment of a run, `build.log`; LT-L3
adds `per-second.csv` (queued reads and the load generator's largest send lag in each second of the
window). A later run overwrites them. The `compose.log` of LT-L2 reaches some 300 MB.

A test builds the server image, creates its deployment, and removes it with its volume. It uses a
Compose project, an image tag and host ports of its own, so that it can run beside a deployment
started by hand:

| Variable | Default |
|---|---|
| `MCPTASKS_SYSTEMTESTS_PROJECT` | `mcptasks-systemtests` (removed with its volume by every test) |
| `MCPTASKS_SYSTEMTESTS_IMAGE` | `mcptasks-systemtests-server:local` |
| `MCPTASKS_SYSTEMTESTS_APP1_PORT`, `_APP2_PORT` | 28081, 28082 |
| `MCPTASKS_SYSTEMTESTS_DB_PORT`, `_TOXIPROXY_PORT` | `postgres`: 25432, `sqlserver`: 21433; 28474 |
| `MCPTASKS_SYSTEMTESTS_ARTIFACTS` | `artifacts/system-tests` (relative to the repository root) |
| `MCPTASKS_LT_L2_MINUTES`, `_RATE`, `_COMPETITORS` | 10, 400 calls/s, 32 competing clients (`pgbench` or `sqlserver-load.sh`) |
| `MCPTASKS_LT_L3_MINUTES` | 5 (measured window, which starts 120 s after the last creation) |

`Infrastructure/` reads the task tables of architecture §5 and, for CH-04, switches on the PostgreSQL
statement log or an Extended Events session of SQL Server, for what MCP and the sample server's log
(read on Compose only) cannot show. `DatabaseProfile.cs` holds what differs between the profiles.
