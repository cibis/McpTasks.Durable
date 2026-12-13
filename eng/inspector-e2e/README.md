# Inspector end-to-end tests (optional)

Drives the real [MCP Inspector](https://github.com/modelcontextprotocol/inspector) in visible browser
windows against several instances of the sample server, the way several clients would use it. It
starts everything, checks the outcome, and removes everything again.

These tests are **optional and separate** from the project's test suites (`tests/`, `eng/test-fast.ps1`).
Nothing in the build or CI runs them; run them when you want to see durable tasks work through a
real MCP client UI.

![Two tasks running with live progress](../../docs/images/inspector-e2e-tasks-running.png)

## What you need

| Requirement | Why |
|---|---|
| Windows with PowerShell 5.1 or newer | The start and stop scripts use PowerShell and Windows tools (`taskkill`, `Get-NetTCPConnection`). Tested on Windows 11. |
| Docker with Compose v2, running | Starts the sample server and PostgreSQL (`deploy/compose`, profile `postgres`). The server image is built by Docker; no .NET SDK is needed for these tests. |
| Node.js with npm | Only to run `npm install`. Tested with Node 20. |
| .NET 10 SDK on the PATH | **Only for `-WithAuth`** (the OAuth login, [below](#sign-in-with-a-real-oauth-login-optional)): it builds the authenticated sample. The other tests need no .NET at all. |
| Google Chrome | The browser that is driven. To use Playwright's own Chromium instead, see [Browser](#browser). |
| Azure CLI, logged in (only `-Target azure`) | `az login`, with the extension `containerapp` (`az extension add --name containerapp`); the task database of the environment must accept this machine's address. No Docker is needed in this target. See [Azure target](#azure-target). |
| Free ports | 18081, 18082, 15432, 18474 (Compose), 18090 (only with `-WithBoard`), 6310 to 6362 (one block of three per client), and one random port per extra instance. With `-WithAuth` also 18180 (Keycloak), 18200 (the authenticated sample) and the blocks 6370 to 6372 (alice) and 6380 to 6382 (bob). All Inspector ports lie in 6310 to 6382 (blocks of three at 6310, 6320, ... 6380). |

You do **not** need to install Node 22 yourself. The Inspector requires Node 22 or newer, so the install
step puts a private copy of Node 22 into `node_modules/` of this folder; your system Node is not changed.

## Install

The first run of the start script installs everything automatically (about a minute, needs internet
access). To install ahead of time:

```powershell
cd eng\inspector-e2e
.\Install-InspectorE2E.ps1
```

This installs, into this folder only: the Inspector (pinned to 2.17.0), Node 22, Playwright, and
Playwright's video recorder (ffmpeg, about 2 MB, stored in your user profile under `ms-playwright`).
It also works around an npm limitation: when the system Node is older than the Inspector asks for, npm
skips one native component, which the script then adds.

## Run

```powershell
cd eng\inspector-e2e

# Automatic: runs the whole scenario in visible windows, writes a report, removes everything.
.\Start-InspectorEnv.ps1 -Mode auto -Sessions 2 -Instances 3 -TasksPerSession 2     # about 9 minutes with the failure scenarios; add -NoFailure for about 4

# Manual: sets everything up and opens one connected window per client; you do the testing.
# Press Enter in the console when you are done: everything is removed.
.\Start-InspectorEnv.ps1 -Mode manual -Sessions 2 -Instances 3
```

| Parameter | Default | Meaning |
|---|---|---|
| `-Mode` | `manual` | `manual`, `auto`, or `up` (start and leave running; remove with `Stop-InspectorEnv.ps1`). |
| `-Sessions` | 2 | Simulated clients (1 to 6). Each has its own Inspector, its own port and its own owner `client-<n>`. |
| `-Instances` | 3 | Server instances (2 to 8): `app1`, `app2`, and `app-extra` replicas. |
| `-TasksPerSession` | 3 | `auto`: long tasks per client. |
| `-NoFailure` | off | `auto`: skip the failure scenarios (saves about 5 minutes). |
| `-WithBoard` | off | All modes: also start the [runtime board](../../samples/McpTasks.RuntimeBoard/README.md), a live page with the instances and the tasks on each, at <http://127.0.0.1:18090> (port 18090 must be free). The URL is printed with the others; teardown removes it. |
| `-WithAuth` | off | `manual` and `up` only (`auto` is refused): also start a real OAuth login: Keycloak (port 18180), the authenticated sample (port 18200) and two extra Inspector windows, **alice** and **bob**, not connected; you sign in. Needs the .NET 10 SDK. See [below](#sign-in-with-a-real-oauth-login-optional). |
| `-AuthClient` | `static` | With `-WithAuth`: `static` puts the registered client `mcp-test-client` in the server entry; `dynamic` leaves it out and the Inspector registers itself. |
| `-KeepRunning` | off | `auto`: leave the environment running afterwards. |
| `-NoBrowserAutomation` | off | `manual`: do not open the windows; open the printed URLs yourself. |
| `-Target` | `local` | `local` (Compose on this machine) or `azure` (the sample server of an on-demand Azure environment; see [Azure target](#azure-target)). |
| `-AzureEnv` | | With `-Target azure`, required: the environment name (`dev1`). |
| `-DryRun` | off | With `-Target azure`: print the plan and every `az` command (read-only and changing) and run nothing. |

Other scripts: `Test-Prerequisites.ps1` (is this machine ready; the start script runs the same check and
says what is missing), `Show-InspectorEnv.ps1` (what is running), `Stop-InspectorEnv.ps1` (remove everything;
safe to run twice, and after a crash; it verifies that nothing is left), `Remove-OldReports.ps1` (delete report
folders older than 7 days, or `-All`).

`Test-Prerequisites.ps1 -WithAuth` also checks the .NET 10 SDK and the OAuth ports. `Rotate-KeycloakKey.ps1` (`-Status`, `-Remove`)
adds or removes a signing key in the test Keycloak (see below).

The failure scenarios need at least two instances. The client's own instance (`app1` for client 1) is never the
one that is killed or stopped. In this environment `app1` has 3 running slots (`compose.e2e.yaml`, added to every
`docker compose` call of these scripts). An instance claims the tasks it enqueues itself first, so the limit is what
makes some of client 1's tasks run on another instance.

To run the same checks yourself, step by step, see [MANUAL-TESTS.md](MANUAL-TESTS.md).

### Azure target

The same manual tests and the same automatic run against the **plain** sample server of an on-demand Azure environment (profile
`hosting`, [SETUP.md section 20](../../deploy/azure/SETUP.md); the sample trusts the `X-Sample-Owner` header, there is no login).
Several replicas of the container app `ca-sample` sit behind one HTTPS ingress.

```powershell
.\Test-Prerequisites.ps1 -Target azure -AzureEnv dev1                       # read-only check of the machine and the environment
.\Start-InspectorEnv.ps1 -Mode auto   -Target azure -AzureEnv dev1 -DryRun   # print the plan and every az command, run nothing
.\Start-InspectorEnv.ps1 -Mode manual -Target azure -AzureEnv dev1           # windows connected to the Azure URL; tests in MANUAL-TESTS.md, "Azure target"
.\Start-InspectorEnv.ps1 -Mode auto   -Target azure -AzureEnv dev1 -NoFailure  # the automatic run without the failure scenarios
.\Start-InspectorEnv.ps1 -Mode auto   -Target azure -AzureEnv dev1 -Sessions 2 -TasksPerSession 2
```

`-Mode manual`, `up` and `auto` work. `-WithBoard`, `-WithAuth` and `-Instances` are refused (no local board, no login, the instances
are the replicas). The environment is read from `.secrets\azure-env-<name>.json` (resource group and URL; the database helper also reads
the connection string of the task database). The Start script checks `az` (installed, logged in, the extension), that the app exists,
that `GET <url>/health/ready` through the ingress answers 200 from this machine, and that the task database can be read; then it reads
the replicas (`az containerapp replica list`). Each client window has one server entry, `azure` (the ingress URL, `protocolEra` modern,
the owner header `client-<n>`).

What differs in the automatic run:

| | Local | Azure |
|---|---|---|
| Instances | `app1`, `app2`, `app-extra-n` | the replica names (the sample prints `CONTAINER_APP_REPLICA_NAME`); a result names the replica that ran the task |
| What ran | the server logs (`docker compose logs`) | the environment's **task database**; see [below](#azure-what-the-task-database-proves). |
| Instance crash (`docker kill`) | scenario `crash` | **Not available**: Azure has no way to kill one replica abruptly. Skipped with a printed reason; stays proven locally. |
| Planned stop (`docker stop`) | scenario `drain` | One scenario (skipped by `-NoFailure`). **restart**: every client starts a long task (grace period + 240 s, at most 600 s, the maximum of the `work` tool) and a short one (40 s); `az containerapp revision restart`; the long tasks must end failed with reason `drained` and the message "The server shut down before the task finished" within 240 s (late stop signal) + drain window + 60 s of the restart (615 s with a grace period of 330 s), the short ones finish, each has one row on the replica it started on (database), then the replicas are replaced, `/health/ready` answers and a new task completes. Informational lines: seconds until the old replicas left the list, and how long each long task ran. **Scale-in by one is skipped** with a printed reason: a scale change creates a new revision that replaces every replica, so scale-in by exactly one replica cannot be provoked from the Azure CLI; the restart scenario covers a planned stop of every replica. |
| Recovery checks | container healthy | replica list, `/health/ready` through the ingress, a new task completes |

The report (`report.html`, `results.json`) names the target and the environment. A full run with the failure scenarios takes about
10 to 20 minutes (the restart waits for the stop delay and the drain window, up to 10 minutes).

#### Azure: what the task database proves

`task-db.ps1` runs fixed `SELECT`s (task ids as parameters) on `mcptasks.finished_tasks`, `active_tasks` and `instances`; it never reads
a request column and writes nothing. A task is found by its id, as the Inspector page shows it. The names of the instances (the replica
name, from `instances.labels`) are collected every 10 s during the run, because the row of a stopped instance is removed. A final move
that is not there yet is awaited for 30 s at most. The sample keeps finished tasks for a day, so the rows of a run can be looked at
afterwards.

| Check | Judged from |
|---|---|
| Each task ran as one task on one instance, with the expected outcome | exactly one row for its id, in `finished_tasks` and not in `active_tasks`, with an instance, the owner, the tool, the status (a throwing tool and an oversized result are `completed` with a tool error as the result) |
| The result names the instance that ran it | the replica name of the stored `instance_id` |
| Cancel | status `cancelled`, and `ended_at` (database clock) within 20 s of the click, shifted by the measured difference of the two clocks |
| Restart | each long task: one row, `failed`, reason `drained`, on the replica its progress named; each short task: one row, `completed`, on that replica; the new task afterwards: `completed` |

These claims need a server log and are **not checked on Azure**; the output and the report list them as such, not as passes: the tool
body was started exactly once (the number of tool starts); the running tool itself stops after the cancel (`tasks/cancel` ends the task
at once, so `ended_at` is when the cancel was recorded); no progress is produced after the cancel; no unexpected errors in the server
logs; no crashes in the server logs.

The failure scenarios **change the environment** (they restart its revision); the system tests of the repository do the same,
so do not run both at once. Everything else only reads.

**Safety.** From the secrets file the scripts take the resource group and the URL; the connection string of the task database
(`appDatabase.connectionString`) is read by `task-db.ps1` alone, used in its own process for the read-only queries, and passwords and
connection strings are never printed, kept in `.state` or handed to another process. `az` calls of the PowerShell scripts pass through a read-only guard. **Stopping never touches Azure**:
`Stop-InspectorEnv.ps1` (and the end of a run) removes only the local Inspector processes and `.state`, verifies that no local port or process
is left, and prints that the environment stays up and how to drop it: `.\eng\azure\Stop-AzureEnv.ps1 -Name <name>`. Only the automatic run's
failure scenarios, in Node (`failure-azure.mjs`), call `az containerapp revision restart`.

Troubleshooting (Azure):

| Symptom | Cause and fix |
|---|---|
| Start says `/health/ready ... answered 403` or `nothing (timeout ...)` | The ingress only lets the address given at Start (`-AllowedIpRange`, your public IPv4 then) through. Your address changed (VPN, another network): `Invoke-RestMethod https://api.ipify.org`, and add it to the ingress or create the environment again. |
| `The Azure CLI extension "containerapp" is missing` | `az extension add --name containerapp`. |
| `The task database of the environment ... cannot be read` | The SQL server's firewall only lets its listed addresses through (Start adds yours). Your address changed: `Invoke-RestMethod https://api.ipify.org`, then `az sql server firewall-rule create` ([SETUP.md](../../deploy/azure/SETUP.md)), or create the environment again. |
| `az` fails with "Failed to load python executable" in a script | A bare `az.cmd` without a shell fails on some machines; the scripts resolve the full path and go through `cmd.exe`. Check `az version` works in your shell. |
| A `(database)` check says "instance ... not seen in mcptasks.instances" | The replica that ran the task disappeared before its name was read (the names are read every 10 s). Look at the task with `task-db.ps1 -Action recent` (MANUAL-TESTS.md, "M11 in Azure"). |
| A replica name in a result is not in the Start output | Replicas change when the app scales or restarts; the Start list is the state at Start. Use `az containerapp replica list`. |
| restart: tasks do not end `drained` | The Container Apps stop signal reaches the old replicas late (45 s or more), so a task must be longer than that plus the drain window: grace + 240 s. With a grace period above about 480 s the `work` tool maximum (600 s) leaves less than 120 s of margin; the check is then reported as skipped. |

### Browser

Default is the installed Google Chrome. To use Playwright's Chromium: run
`node node_modules\playwright\cli.js install chromium` once, then set `INSPECTOR_E2E_BROWSER=chromium`
before starting. `INSPECTOR_E2E_WIDE=1` makes one wide window per client (used for documentation screenshots).

### Watching it live: the runtime board

Add `-WithBoard` to any mode and open <http://127.0.0.1:18090> next to the Inspector windows: every task
you or the test starts appears on the instance that runs it, with its progress message, and a killed or
stopped instance turns grey with the reason. It is read-only and local only.

![The runtime board during a run](../../docs/images/runtime-board-inspector.png)

### Sign in with a real OAuth login (optional)

```powershell
.\Start-InspectorEnv.ps1 -Mode manual -WithAuth                  # or -Mode up; add -AuthClient dynamic for dynamic registration
```

Besides the normal environment (PostgreSQL profile) this starts, in the same Compose project, a throwaway Keycloak
(profile `auth`, <http://127.0.0.1:18180>), builds and starts `samples/McpTasks.Sample.Authenticated` on
`http://127.0.0.1:18200/mcp` (a background process; log in `.state\auth-sample.log`), and two more Inspector sessions,
**alice** and **bob**, each with its own port block (6370 and 6380), its own browser window and its own token store.
The windows are **not** connected: you switch on the server `authsample`, the browser goes to Keycloak, you sign in
(`alice` / `Alice-Throwaway-1`, `bob` / `Bob-Throwaway-1`, the realm's throwaway test users), and you are back in the
Inspector with a real token. The console prints the addresses, users and the Keycloak admin console. The steps and the expected
results are in [MANUAL-TESTS.md](MANUAL-TESTS.md), "Sign in with a real OAuth login" (A1 to A9, including
token refresh, key rotation with `Rotate-KeycloakKey.ps1`, and dynamic registration). It is not part of the automatic mode.

## What the sample server offers

The tests use the tools of the sample server (`samples/McpTasks.Sample.Server`): `work` (random 60 to
120 s, reports progress every 5 s, returns its marker, instance and timings), `ask` (asks the client a
question), `fail` (throws), `big` (returns more than a task can store), and `sleep`.

![A question the server asks the client while the task waits](../../docs/images/inspector-e2e-question-dialog.png)

## What the automatic run checks

Per client, then for the whole run. A three-client run makes about 100 checks.

| Area | Check |
|---|---|
| Long tasks | Each finishes with a result naming its marker and instance; planned time is 60 to 120 s; real time matches; progress messages are seen while running. |
| Cancel | A running task shows progress, then ends `cancelled`; the tool stops within 20 s and produces no progress afterwards. |
| Questions | `ask` shows `input_required`; the given answer is in the result; "decline" is reported as such; cancelling the dialog cancels the task. |
| Errors | A tool that throws returns its error as the task result; an oversized result is refused with a clear message. |
| Server log | Every task ran exactly once with the expected outcome; the instance in the result is the one that logged it; no unexpected errors or crashes. In the [Azure target](#azure-what-the-task-database-proves) these are judged from the task database, as far as it can show them. |
| Instance crash | An instance running tasks is killed (`docker kill`). Its tasks end `failed` with reason `instance_dead` and the message "The instance running the task stopped responding", within 180 s (about 100 s with default settings). They are **not** re-run elsewhere (server log). Tasks on other instances are unaffected and complete. After a restart the instance is healthy and a new task completes. |
| Planned stop | An instance running tasks is stopped (`docker stop`, drain). Its tasks end `failed` with reason `drained` and the message "The server shut down before the task finished", within 70 s. Others complete; recovery as above. |
| Isolation | No client sees another client's tasks or results. |

![A finished task](../../docs/images/inspector-e2e-task-completed.png)

![The report of a run](../../docs/images/inspector-e2e-report.png)

Output goes to `reports/<time>/` (ignored by git): `report.html` (checks and tasks), one video and one
Playwright trace per client, and screenshots. Open a trace with
`node node_modules\playwright\cli.js show-trace reports\<time>\trace-session-1.zip`. A run produces about
100 MB; delete old report folders when you no longer need them.

## Files

| File | Purpose |
|---|---|
| `Start-InspectorEnv.ps1`, `Stop-InspectorEnv.ps1`, `Show-InspectorEnv.ps1` | Start (with prerequisite check), remove, show. |
| `Test-Prerequisites.ps1`, `Install-InspectorE2E.ps1`, `Remove-OldReports.ps1` | Check this machine, install the tools, delete old reports. |
| `lib.ps1` | Shared helpers: install, state, the OAuth mode (`Start-AuthEnvironment`), teardown and its verification. |
| `Rotate-KeycloakKey.ps1` | `-WithAuth` only: add or remove a signing key in the test Keycloak (`-Status` lists them). |
| `ui.mjs` | Everything that knows the Inspector's web page (selectors). If a new Inspector version changes its UI, this is the file to adapt. |
| `quick.mjs` | The short scenarios: cancel, answer, decline, dialog cancel, fail, big. |
| `failure.mjs` | The failure scenarios: an instance is killed, another is stopped; restart and recovery. |
| `azure.mjs`, `failure-azure.mjs`, `azure-lib.ps1` | The Azure target: the `az` runner, the replica parsers and the provider (`azure.mjs`); the revision-restart scenario and the skipped scale-in line (`failure-azure.mjs`); read-only PowerShell helpers, the refused parameter combinations and the dry run (`azure-lib.ps1`). |
| `azure-db.mjs`, `task-db.ps1` | The Azure target's task database: the fixed read-only queries (`task-db.ps1`; `-Action recent -AsTable` prints the newest tasks) and the checks judged from their rows (`azure-db.mjs`). |
| `tests/azure.test.mjs`, `tests/Test-AzureMode.ps1` | Tests of that code with a fake `az` and database fixtures (no Azure): `node --test tests\azure.test.mjs` and `powershell -File tests\Test-AzureMode.ps1`. |
| `run-scenario.mjs` | Automatic mode: runs the scenarios, checks what ran (server log, or the task database in Azure), writes the report. |
| `open-sessions.mjs` | Manual mode: opens the connected windows (and, with `-WithAuth`, the alice and bob windows, not connected). |
| `package.json`, `package-lock.json` | Pinned tools. |
| `MANUAL-TESTS.md` | The same tests, by hand. |

Ignored by git: `node_modules/`, `.state/` (runtime state: ports, Inspector API tokens, and with `-WithAuth` the folders `auth-*` with the OAuth token stores), `reports/`.

## Safety

- Everything runs on `127.0.0.1`. Each Inspector gets a random token at start; nothing is stored beyond `.state/`.
- With `-WithAuth`, the OAuth tokens of alice and bob live only in `.state\auth-alice` and `.state\auth-bob` (a file store,
  so nothing goes to the Windows credential store). `.state/` is ignored by git, and teardown deletes these folders.
  The passwords in the output and in the documents are the realm's throwaway test passwords
  (`deploy/compose/README.md`); Keycloak runs in dev mode on `127.0.0.1` only. The documents never contain a token.
- The database passwords are the development defaults of `deploy/compose` (local only, see its README).
- Reports contain screenshots, videos and traces of the Inspector pages only.
- Teardown removes the containers, volumes, network and processes of this environment (Compose project
  `mcptasks-insp`) and checks that none are left. It does not touch other Docker projects.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| "These ports are in use" | Another program or a previous run uses the port. Run `Stop-InspectorEnv.ps1`; if it persists, find the owner with `Get-NetTCPConnection -LocalPort <port>`. |
| "A previous environment is recorded" | A run did not end cleanly. Run `Stop-InspectorEnv.ps1`. |
| Inspector shows no Tasks tab | The server entry must say `"protocolEra": "modern"`; the scripts write it. |
| First start takes minutes | Docker builds the server image the first time; later starts take about 20 s. |
| `ffmpeg` / "Video rendering requires ffmpeg" | Run `.\Install-InspectorE2E.ps1` (or delete `node_modules\.setup-complete` and start again). |
| `-WithAuth`: "needs the .NET 10 SDK" | Install it (`dotnet --list-sdks` must list a 10.x). Only this mode needs .NET. |
| `-WithAuth`: Keycloak is slow to start | About 30 s on a new container, longer when the image is pulled the first time. The script waits for the realm's discovery document (up to 2 minutes). |
| Connecting `authsample` fails with `403` on client registration | `-AuthClient dynamic` against an old realm (before the realm trusted the Inspector's address): tear down and start again; or use the default `static` client. |
| Tokens ended up in the Windows credential manager, or an old login reappears | The Inspector was started without the file store. The scripts set `MCP_INSPECTOR_SECRET_STORE=file`, `MCP_STORAGE_DIR` and `MCP_INSPECTOR_SECRET_FILE`; by hand, set all three. |
| The Inspector shows no configured server, or the secret file is not found, with a hand-started Inspector | The three paths must use forward slashes (`C:/...`), also when you start from Git Bash or PowerShell. |
| A check fails after an Inspector upgrade | The page changed: adapt `ui.mjs`, and `INSPECTOR_E2E_WIDE=1` screenshots help to see what is shown. |
