# Running the Inspector tests by hand

The automatic mode (`Start-InspectorEnv.ps1 -Mode auto`) checks everything below for you. This guide
performs the same tests yourself, step by step, in the Inspector UI, so you can see and judge each result.

Contents: [Set up](#set-up) · [M1 Connect](#m1-connect) · [M2 Long task](#m2-a-long-task-with-progress) ·
[M3 Several at once](#m3-several-tasks-at-once) · [M4 Cancel](#m4-cancel-a-running-task) ·
[M5 Answer](#m5-answer-a-question) · [M6 Decline](#m6-decline-a-question) ·
[M7 Cancel the dialog](#m7-cancel-the-question-dialog) · [M8 Failing tool](#m8-a-tool-that-throws) ·
[M9 Oversized result](#m9-an-oversized-result) ·
[M10 Isolation](#m10-clients-are-isolated) · [M11 Server log](#m11-the-server-log-agrees) · [M12 Crash](#m12-an-instance-crashes) ·
[M13 Planned stop](#m13-an-instance-is-stopped-in-a-planned-way) ·
[Azure target](#azure-target) · [OAuth login (A1 to A9)](#sign-in-with-a-real-oauth-login-optional-needs-the-net-10-sdk) · [Tear down](#tear-down) · [Appendix: set up without the scripts](#appendix-set-up-without-the-scripts)

## Set up

From the repository root, with Docker running:

```powershell
cd eng\inspector-e2e
.\Start-InspectorEnv.ps1 -Mode manual -Sessions 2 -Instances 3
```

The first run installs the tools and builds the server image (a few minutes); later runs take about
half a minute. When it is ready, two Chrome windows open, one per simulated client (**client 1** and
**client 2**), each already connected and showing the `work` tool. The console lists the three server
instances (`app1`, `app2` and a replica) and the Inspector addresses. Keep the console open.

Each window is one client with its own owner name (`client-1`, `client-2`). It talks to one instance;
the tasks it starts can run on any instance.

Markers: every tool takes a free-text **marker**. Use the markers suggested below (`c1-...` for client 1,
`c2-...` for client 2) so you can find each task in the results and in the server log.

How to run a tool in the Inspector: open the **Tools** tab, click the tool in the list, fill the fields,
press **Execute Tool**. The **Tasks** panel on the right shows the task with its status.

Optional: add `-WithBoard` to the command above and open <http://127.0.0.1:18090> in another window to see
the instances and the tasks running on each, live, while you do the tests below.

If you prefer to set everything up yourself without the scripts, see the [appendix](#appendix-set-up-without-the-scripts).

## M1 Connect

1. In a window, open the **Servers** tab.
2. The server (`app1` for client 1, `app2` for client 2) shows **Connected**, **Streamable HTTP** and
   **MCP 2026-07-28**.

Expected: connected, protocol 2026-07-28. If it says `MCP 2025-11-25`, the server entry lacks
`"protocolEra": "modern"` and no Tasks are shown.

## M2 A long task with progress

Client 1.

1. **Tools** > `work`. Marker `c1-long`. Leave `minSeconds` 60 and `maxSeconds` 120. **Execute Tool**.
2. Watch the **Tasks** panel: the task is **Active** and **WORKING**, first with status "Queued", then with
   a progress message such as `c1-long: 15/87 s on app2`. The number after the slash is the planned duration;
   it is drawn at random between 60 and 120. The message advances while the task runs (the server stores a
   new status at most every 15 seconds).
3. Wait for the end (one to two minutes). The task becomes **COMPLETED**, and the result reads:
   `work c1-long finished on <instance>: planned <N> s, ran <M> s, started <time>, ended <time>`.

Expected: `N` is between 60 and 120, `M` equals `N` (give or take a second), the instance is one of
`app1`, `app2` or the replica's container id, and the marker is the one you typed.

## M3 Several tasks at once

Client 1 and client 2.

1. In client 1 start `work` with marker `c1-a`, then without waiting select `work` again and start `c1-b`.
2. In client 2 start `c2-a` and `c2-b` the same way.
3. Each window's **Tasks** panel shows **Active (2)**, and each task has its own progress message with its own
   marker and planned duration.

Expected: four tasks, four different markers and durations, each finishing with a result that names its
marker. Several may run on the same instance, others on different ones.

Wait until all four have finished before M4, so that only one task is active when you cancel it.

## M4 Cancel a running task

Client 1, no other task active.

1. `work`, marker `c1-cancel`, **Execute Tool**.
2. Wait until a progress message `c1-cancel: 5/<N> s on <instance>` appears.
3. Press **Cancel Task** in the Tasks panel.

Expected: the task becomes **CANCELLED** within a few seconds and its last progress message stays at the value
it had. It never produces a `finished on ...` result. The server log (M11) shows the tool ended with outcome
`cancelled`, within 20 seconds of your click, and no further progress lines for the marker.

## M5 Answer a question

Client 1.

1. **Tools** > `ask`. Question `What is 6 times 7?`, marker `c1-answer`. **Execute Tool**.
2. A dialog **Elicitation Request** opens with the question; in the Tasks panel the task shows
   **INPUT REQUIRED**.
3. Type `42` in the **answer** field and press **Submit**.

Expected: the task completes with the result `answer '42' received on <instance>; marker=c1-answer`.

![The question dialog](../../docs/images/inspector-e2e-question-dialog.png)

## M6 Decline a question

Client 1.

1. `ask`, any question, marker `c1-decline`. **Execute Tool**.
2. In the dialog press **Decline**.

Expected: the result is `no answer (decline) on <instance>; marker=c1-decline`.

## M7 Cancel the question dialog

Client 1.

1. `ask`, any question, marker `c1-dialogcancel`. **Execute Tool**.
2. In the dialog press **Cancel** (the left button, not **Decline**).

Expected: the whole task ends **CANCELLED**; there is no result. The server log shows the tool ended with
outcome `cancelled` or `completed` (the tool either is interrupted or receives the "cancel" answer first; both are right).

## M8 A tool that throws

Client 1.

1. `fail`, marker `c1-fail`. **Execute Tool**.

Expected: the task is **COMPLETED** (the task itself worked) and the result is an error:
`Tool Error: An error occurred invoking 'fail': fail was asked to fail on <instance>; marker=c1-fail`.
The server log shows one error line for it; that one is expected.

## M9 An oversized result

Client 1.

1. `big`, marker `c1-big`. **Execute Tool**.

Expected: the result is the error `The tool result was too large: the limit is 1048576 bytes. The tool author
should return a link to the result instead.` A task cannot store more than 1 MiB.

## M10 Clients are isolated

1. In client 1's **Tasks** panel, note the task ids and markers (`c1-...`).
2. Look at client 2's **Tasks** panel.

Expected: client 2 shows only its own tasks (`c2-...`). No task id, marker or result of client 1 appears in
client 2's window, and the other way round. (They are different owners: `client-1` and `client-2`.)

## M11 The server log agrees

The instances log every tool start and end. For one marker:

```powershell
docker compose -f deploy/compose/compose.yaml --profile postgres -p mcptasks-insp logs --no-log-prefix --no-color |
  Select-String 'marker=c1-long'
```

Expected output: exactly one `tool_started` line and one `tool_ended ... outcome=completed` line, on the instance
named in the result, with `tool_tick` lines every 5 seconds in between. For the other markers:

| Marker | Expected `tool_ended` outcome | Started and ended |
|---|---|---|
| `c1-long`, `c1-a`, `c1-b`, `c2-a`, `c2-b` | `completed` | once each |
| `c1-cancel` | `cancelled`, within 20 s of your click; no `tool_tick` afterwards | once |
| `c1-answer`, `c1-decline`, `c1-big` | `completed` | once |
| `c1-dialogcancel` | `cancelled` or `completed` | once |
| `c1-fail` | `failed` | once |
| `fc-...`, `fd-...` on the killed or stopped instance (M12, M13) | none for a crash; no re-run | `tool_started` once, never again |

No error should appear except the one for `c1-fail` (and, if you did M13, `Unhealthy` readiness lines from the
instance while it drained):

```powershell
docker compose -f deploy/compose/compose.yaml --profile postgres -p mcptasks-insp logs --no-log-prefix --no-color |
  Select-String ' fail: | crit: ' | Select-String -NotMatch 'c1-fail|c2-fail'
```

Expected: no lines.

## M12 An instance crashes

Client 1, which talks to `app1`. The victim must be another instance, so that the client keeps its connection.

1. Start four tasks: `work` with markers `fc-1` to `fc-4`, `minSeconds` 40 and `maxSeconds` 40.
2. After about 10 seconds the progress messages show on which instance each runs
   (`fc-1: 5/40 s on app2`). Pick an instance **other than `app1`** that runs at least one of them. If every
   task runs on `app1`, start more tasks.
3. Kill that instance. For `app2` (use its container id instead for the replica):

   ```powershell
   docker kill mcptasks-insp-app2-1
   ```

4. Watch the Tasks panel for about two minutes.

Expected:
- The tasks that ran on the killed instance end **FAILED** after about 100 seconds (at the latest 180), with the
  message `The instance running the task stopped responding.` In the task's raw JSON (**Full Task Object**), the
  error carries `"reason": "instance_dead"`.
- The tasks on the other instances are not affected: they finish normally after 40 seconds.
- The failed tasks are **not** run again elsewhere: in the server log (M11), each failed marker has exactly one
  `tool_started` line and no `tool_ended` line.

Recovery: `docker start mcptasks-insp-app2-1`, wait until `docker ps` shows it `(healthy)` (under a minute), then
run `work` with `minSeconds` and `maxSeconds` 8 and marker `fc-after`. Expected: it completes normally.

## M13 An instance is stopped in a planned way

Same preparation as M12 with markers `fd-1` to `fd-4`, but with 60 seconds each.

1. Find an instance other than `app1` that runs one of them, and stop it (this takes about 30 seconds):

   ```powershell
   docker stop mcptasks-insp-app2-1
   ```

2. Watch the Tasks panel.

Expected:
- About 35 seconds after the stop (at the latest 70), the tasks that ran on the stopped instance end **FAILED**
  with the message `The server shut down before the task finished.` and `"reason": "drained"`.
- Tasks on the other instances complete.
- While the instance drains, its `/health/ready` answers 503 and the log shows an `Unhealthy` readiness line; this
  is expected and tells a load balancer to stop sending it work.

Recovery as in M12 (`docker start`, marker `fd-after`).

## Sign in with a real OAuth login (optional, needs the .NET 10 SDK)

The tests above need no login. These tests use the **authenticated sample** (`samples/McpTasks.Sample.Authenticated`),
which accepts only a bearer token, and a real identity provider (a throwaway Keycloak from `deploy/compose`, profile
`auth`). The Inspector does the whole OAuth flow in the browser: redirect to Keycloak, sign in, back, token, silent refresh.
You need the .NET 10 SDK (the script builds the sample once) and free ports 18180 (Keycloak) and 18200 (the sample).

```powershell
cd eng\inspector-e2e
.\Start-InspectorEnv.ps1 -Mode manual -WithAuth
```

Besides the normal sessions, the script starts Keycloak, builds and starts the sample, and opens **two more windows**,
**alice** and **bob**. They are **not connected**: you switch on the server `authsample` in each. Each window is a
separate browser, so the Keycloak session of one user is not shared with the other. The console prints the Inspector
addresses, the users and their passwords (throwaway test users of the realm: `alice` / `Alice-Throwaway-1`,
`bob` / `Bob-Throwaway-1`) and the Keycloak admin console (`http://127.0.0.1:18180/admin/`, user `kc-admin-throwaway`,
password `Kc-Admin-Throwaway-1`). Keycloak needs about 30 seconds on its first start. The normal sessions are not needed
for these tests; start with `-Sessions 1 -Instances 2` to keep the setup small.

The sample's tools: `sleep` (argument `seconds`) and `whoami` (no argument).

### A1 Connect as alice

In the **alice** window:

1. **Servers** tab: the server `authsample` is listed, not connected. Switch it on (the toggle next to its name).
2. The browser goes to the Keycloak login page ("Sign in to your account").
3. Sign in as `alice` / `Alice-Throwaway-1`.
4. The browser returns to the Inspector, and `authsample` shows **Connected**.
5. Open **Connection Info** > **OAuth Details**.

Expected: connected, protocol 2026-07-28. OAuth Details show the state **AUTHORIZED** and the client id
`mcp-test-client` (with `-AuthClient dynamic`, a generated client id, see A8).

### A2 Who am I

Alice's window. **Tools** > `whoami` > **Execute Tool**.

Expected: a result like `{"iss":"http://127.0.0.1:18180/realms/mcptasks","sub":"<alice's id>","claimTypes":["iss","sub"]}`.
The issuer is the realm URL, the subject is Keycloak's id of alice (a UUID; stable during one run, a new Keycloak container creates new ids), and `claimTypes` lists
only `iss` and `sub`: a task replays the stored call with only these two claims, no email, audience or scope.
(In the Keycloak admin console, realm `mcptasks` > Users > alice, the **ID** is that subject.)

### A3 A task is visible

Alice's window. **Tools** > `sleep`, `seconds` 300, **Execute Tool**.

Expected: the **Tasks** panel shows the task **WORKING**. Note its task id (open **Full Task Object**; a long hexadecimal
string). It stays in the list when you switch tabs.

### A4 Bob does not see alice's task

1. In the **bob** window switch on `authsample` and sign in as `bob` / `Bob-Throwaway-1` (the Keycloak page shows no
   memory of alice: this is another browser).
2. **Tools** > `whoami`: the `sub` is bob's, not alice's.
3. **Tasks** panel: it does **not** list alice's task (it is empty, or holds only bob's own tasks).
4. By hand, ask for alice's task with bob's token. Take bob's access token from the Inspector (**Connection Info** >
   **OAuth Details**, show the access token) into a shell variable. **Do not paste it into a file, a chat or a document.**

   ```powershell
   $token = Read-Host 'bob access token'          # paste it here; it stays in this shell only
   $taskId = '<alice task id from A3>'
   $meta = '{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"manual","version":"1"},"io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.modelcontextprotocol/tasks":{}}}}'
   $body = '{"jsonrpc":"2.0","id":1,"method":"tasks/get","params":{"taskId":"' + $taskId + '","_meta":' + $meta + '}}'
   curl.exe -s -X POST http://127.0.0.1:18200/mcp `
     -H "Authorization: Bearer $token" -H "Content-Type: application/json" -H "Accept: application/json, text/event-stream" `
     -H "MCP-Protocol-Version: 2026-07-28" -H "Mcp-Method: tasks/get" -H "Mcp-Name: $taskId" -d $body
   ```

   Run it a second time with `$taskId = '0123456789abcdef0123456789abcdef'` (an id that does not exist).

Expected: both answers are the same not-found error (only the id in the text may differ). A task of another user is
indistinguishable from an unknown task. Without the `Authorization` header the answer is `401`. If the call answers
`401` with a token you just copied, it has expired (they live 5 minutes): copy a fresh one. If the answer complains about
`_meta`, the names differ in your Inspector version: copy the `_meta` of any request shown in the Inspector's
**Network** tab.

### A5 Clear OAuth state, connect again

Alice's window.

1. **Connection Info** > **OAuth Details** > **Clear OAuth state and disconnect**. The server shows disconnected.
2. Switch `authsample` on again.

Expected: the browser goes to Keycloak and straight back, **without asking for the password**: Keycloak's own session
cookie in this browser is still valid (and `whoami` works as alice). To sign in as a different user, use a **private
window** (or clear the site data of `127.0.0.1:18180`), see A9.

### A6 Silent token refresh

The access token lives 5 minutes. Alice's window, connected.

1. Run `whoami` once and note the time.
2. Wait about **6 minutes**, without touching the connection.
3. Run `whoami` again.

Expected: it works, with the same `sub`, and **no** login page appears: the Inspector got a new token with the refresh
token in the background. In **Network** you see a request to `.../protocol/openid-connect/token` shortly before the call.

### A7 Key rotation

Needs a connected session (alice). The sample caches Keycloak's signing keys: `KeyRefreshIntervalMinutes` 15 and
`UnknownKeyRefreshSeconds` 30 (both settings of the sample, `docs/guides/authentication.md`, "Key rotation and revocation").

```powershell
.\Rotate-KeycloakKey.ps1 -Status      # the keys now: one id, priority 100
.\Rotate-KeycloakKey.ps1              # adds a key with priority 200; new tokens are signed with it
```

1. In alice's window: **Clear OAuth state and disconnect**, switch `authsample` on again (no password, A5) and run `whoami`.
   The new token has the new key id, which the sample does not know yet.
2. If `whoami` fails with an authentication error, wait 2 seconds and run it again. **One retry may be needed**: the
   first refused token starts the sample's background key refresh (at most once per 30 seconds).

Expected: `whoami` works at the latest on the second try, same `sub`.

Then take the key away:

```powershell
.\Rotate-KeycloakKey.ps1 -Remove
```

Expected: a token signed by the removed key stays accepted until the sample refreshes its keys, at most about
**15 minutes plus 60 seconds** later (a request starts the refresh; restarting the sample ends it at once). Check
by running `whoami` with the old token (no new login) now and again after about 16 minutes: the last one is refused,
and the Inspector asks you to sign in again, or signs in silently with the refresh token (new token, built-in key).
Use `-Status` at any time; it lists key ids and priorities only.

### A8 The Inspector registers itself (dynamic registration)

Stop the environment (Tear down below), then start it with the client left out of the server entry:

```powershell
.\Start-InspectorEnv.ps1 -Mode manual -WithAuth -AuthClient dynamic
```

Repeat A1 and A2. Expected: the same login and the same `whoami` result, but OAuth Details shows another, generated client
id (Keycloak's anonymous client registration, which the realm allows for the Inspector's address), not `mcp-test-client`.
If the registration is refused with `403`, the realm in your Keycloak container is an old one: tear down and start again.

### A9 A different user in the same window

Alice's window, connected.

1. **Clear OAuth state and disconnect**.
2. Open a **private window**, open the Inspector address of alice's session in it (the address printed at start,
   with `MCP_INSPECTOR_API_TOKEN=`) and switch `authsample` on.
3. The Keycloak page asks for credentials (the private window has no session). Sign in as `bob` / `Bob-Throwaway-1`.
4. `whoami` shows bob's `sub`.

Expected: the user is whoever signs in at Keycloak; the Inspector holds only the token. Without the private window
(step 2), step 3 would sign alice in again with no password (A5).

### What to look at in the Keycloak admin console

`http://127.0.0.1:18180/admin/` (user `kc-admin-throwaway`, password `Kc-Admin-Throwaway-1`), realm `mcptasks`:

- **Sessions**: the signed-in sessions of alice and bob; ending one makes the next token refresh fail and the Inspector
  asks for a login.
- **Clients**: `mcp-test-client` (A1) and, after A8, a client the Inspector registered itself.
- **Realm settings** > **Keys**: the signing keys; after A7 two active RS256 keys, then one again.

### Tear down (OAuth)

Press **Enter** in the console, or run `.\Stop-InspectorEnv.ps1`. It also stops the sample and the extra Inspectors,
removes the Keycloak container, deletes the folders `.state\auth-*` (token stores and API tokens of alice and bob), and
verifies that the ports 18180, 18200 and the Inspector ports (6310 to 6382) are free.

### Without the scripts (OAuth)

Windows PowerShell. Compose commands in `deploy\compose`, Inspector commands in `eng\inspector-e2e`; the Inspector
tools are installed as in the [appendix](#appendix-set-up-without-the-scripts) below.

```powershell
# 1. Database and Keycloak, one project (first Keycloak start pulls the image; ready in about 30 s)
cd deploy\compose
docker compose --profile postgres --profile auth -p mcptasks-insp up --wait db keycloak
# check: http://127.0.0.1:18180/realms/mcptasks/.well-known/openid-configuration answers 200

# 2. Build the sample (the output is not named after the project)
cd ..\..\samples\McpTasks.Sample.Authenticated
dotnet build -c Release
$dll = (Resolve-Path ..\..\artifacts\bin\McpTasks.Sample.Authenticated\release\mcp-server-authenticated.dll).Path

# 3. Migrate as the owner, then serve as the application role
$env:ConnectionStrings__Tasks = 'Host=127.0.0.1;Port=15432;Database=mcptasks;Username=mcptasks_owner;Password=owner-dev-password'
dotnet $dll migrate
$env:ConnectionStrings__Tasks = 'Host=127.0.0.1;Port=15432;Database=mcptasks;Username=mcptasks_app;Password=app-dev-password'
$env:Authentication__Authority = 'http://127.0.0.1:18180/realms/mcptasks'
$env:Authentication__Audience = 'http://127.0.0.1:18200/mcp'
$env:Authentication__ResourceUrl = 'http://127.0.0.1:18200/mcp'
$env:Authentication__RequireHttpsMetadata = 'false'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:18200'
dotnet $dll                       # leave running; check http://127.0.0.1:18200/.well-known/oauth-protected-resource
```

Inspector configuration `alice.json` (UTF-8 without a byte-order mark). Leave out the `oauth` block to let the
Inspector register itself (A8):

```json
{ "mcpServers": { "authsample": { "type": "http", "url": "http://127.0.0.1:18200/mcp", "protocolEra": "modern",
                                  "oauth": { "clientId": "mcp-test-client" } } } }
```

Start the Inspector with its own token storage, on files, so that nothing goes to the Windows credential store (use forward
slashes in these three paths; use `bob.json` and ports 6380 to 6382 for the second user in another window):

```powershell
$d = 'C:/path/to/a/folder/alice-store'; New-Item -ItemType Directory -Force $d | Out-Null
$env:MCP_STORAGE_DIR = $d; $env:MCP_INSPECTOR_SECRET_STORE = 'file'; $env:MCP_INSPECTOR_SECRET_FILE = "$d/secrets.json"
$env:CLIENT_PORT = '6370'; $env:MCP_SANDBOX_PORT = '6371'; $env:MCP_APP_ORIGIN_PORT = '6372'
$env:MCP_AUTO_OPEN_ENABLED = 'false'; $env:MCP_INSPECTOR_API_TOKEN = 'replace-with-a-random-string-0123456789'
.\node_modules\.bin\node.cmd .\node_modules\@modelcontextprotocol\inspector\clients\launcher\build\index.js --web --config alice.json
```

Open `http://127.0.0.1:6370?MCP_INSPECTOR_API_TOKEN=<your token>` in a browser (a second, separate browser or a private
window for bob) and continue with A1. When done: stop the Inspector and the sample (Ctrl+C), delete the folder with the
token store, and run `docker compose --profile postgres --profile auth -p mcptasks-insp down --volumes --remove-orphans`.

### What is not verified

Only this combination was tried: Inspector 2.17.0, Keycloak 26.8.2, the sample above, Chrome on Windows. **Not verified**:
Microsoft Entra ID or any other hosted provider (its consent screens, token lifetimes, key rollover, the `aud` and
`scp` claims differ), other MCP clients, a client that must log in again after the refresh token expires, and logins
through a corporate proxy. The Keycloak realm is a test fixture (anonymous client registration is open), not a model for production.

## Azure target

The same tests against the sample server of an on-demand Azure environment (profile `hosting`, created by
`eng\azure\Start-AzureEnv.ps1`): the **plain** sample, which takes the owner from the `X-Sample-Owner` header, no login.

```powershell
cd eng\inspector-e2e
.\Start-InspectorEnv.ps1 -Mode manual -Target azure -AzureEnv dev1 -Sessions 2
```

Needs `az login`, the CLI extension `containerapp`, and a machine whose public address is the one given at
Start of the environment: **the ingress and the SQL server's firewall only accept that address** (`-AllowedIpRange`). From another
network or behind a VPN the check at Start fails (403, a timeout, or a refused database connection). `.\Test-Prerequisites.ps1 -Target azure -AzureEnv dev1` checks all of it and changes
nothing. `-WithBoard` and `-WithAuth` are refused. Nothing is started in Docker. When you press Enter, only the local
Inspector windows and processes are removed; **the Azure environment stays up and keeps costing money**: drop it with
`.\eng\azure\Stop-AzureEnv.ps1 -Name dev1`.

Each window is one client (`client-1`, `client-2`) with one server entry, `azure`, whose URL is the ingress; every call can land
on any replica. M1 to M10 are done exactly as above, with these differences:

| Test | In Azure |
|---|---|
| Instances | There is no `app1`, `app2`. The instance in a result and in a progress message (`c1-long: 5/90 s on <instance>`) is the **replica name**, for example `ca-sample--0000001-69fddf84f4-pfzms`. List the replicas: `az containerapp replica list -g rg-mcptasks-dev-<name> -n ca-sample --query "[].name" -o tsv` |
| M2 to M10 | Same steps and expected results. Pages answer a little slower than locally; the first call after an idle period can take a moment. |
| M11 server log | Look at the task database or the runtime board (below); the console log of one replica shows its last 300 lines only. The instance name is the replica name. |
| M12 crash | **Not available.** Azure has no way to kill one replica abruptly; the crash stays proven locally (and by the chaos tests). |
| M13 planned stop | Replaced by M13a below (revision restart). Scale-in by one (M13b) is not available. |

### M11 in Azure: what ran

The task database, from `eng\inspector-e2e` (read-only; the newest 60 finished tasks and the active ones):

```powershell
.\task-db.ps1 -Action recent -AsTable -SecretsFile ..\..\.secrets\azure-env-dev1.json
```

or the runtime board, a live page on this machine (from the repository root; its first start creates a read-only SQL user for it):
`.\eng\azure\Show-AzureBoard.ps1 -Name dev1`, and `-Stop` afterwards.

Expected: each task you started is **one** row, `finished`, with the expected status (`completed`; `cancelled`; a `fail` or `big` task
is `completed` with a tool error as its result), not also `active`, and its `instance` is the replica named in the result (find a task by
its id, or by the marker in the result text). The instance column is empty for a replica that is gone. The table does not show what only
a server log shows: how often the tool body started, progress after a cancel, error lines.

Last console lines of one replica, if you want the log itself (300 lines at most, so busy runs lose the start):

```powershell
$rg = 'rg-mcptasks-dev-dev1'
$rev = az containerapp show -g $rg -n ca-sample --query properties.latestRevisionName -o tsv
az containerapp logs show -g $rg -n ca-sample --type console --tail 300 --format text --follow false --revision $rev --replica <replica>
```

### M13a Revision restart (every replica is stopped in a planned way)

Read the termination grace period first (the long task is that plus 240 s; `$rg = 'rg-mcptasks-dev-dev1'`): `az containerapp show -g $rg -n ca-sample --query properties.template.terminationGracePeriodSeconds -o tsv`
(330 s in the on-demand environment; the drain window is 15 s shorter).

1. Client 1: start `work`, marker `ar-long`, `minSeconds` and `maxSeconds` 570 (grace period + 240 s, at most 600), and `ar-short`
   with 40 and 40. Client 2 may do the same with `ar-long2` and `ar-short2`. Wait until the progress messages show a replica.
2. Restart the revision (all its replicas):

   ```powershell
   $rev = az containerapp show -g $rg -n ca-sample --query properties.latestRevisionName -o tsv
   az containerapp revision restart -g $rg -n ca-sample --revision $rev
   ```

3. Watch the Tasks panel for about ten minutes. Container Apps start the new replicas first and signal the old ones only later (45 s or more). The Inspector may report errors while no replica is ready; they pass.

Expected:
- `ar-short` finishes normally. `ar-long` ends **FAILED** about 6 to 7 minutes after the restart (stop delay plus the drain window, at most 615 s), with the message
  `The server shut down before the task finished.` and `"reason": "drained"`.
- No task is run again: in the task database (M11 in Azure) `ar-long` is one row, `failed`, `drained`, with no other row for its id.
- New replicas appear (new names; `az containerapp replica list`), `https://<app>/health/ready` answers 200 again, and a new `work` task
  (8 s, marker `ar-after`) completes.

### M13b Scale-in by one replica: not available

A scale change (`az containerapp update --min-replicas ... --max-replicas ...`) creates a **new revision** that replaces every replica, so
scale-in by exactly one replica cannot be provoked from the Azure CLI. M13a (the revision restart) covers a planned stop of every replica.

What to look at: the instance name in each result (replica names, several different ones across tasks), the health endpoint through the
ingress after each change, and the row of every task in the task database (exactly one).

## Tear down

Press **Enter** in the console that runs `Start-InspectorEnv.ps1`. It closes the Inspectors and windows,
removes the containers, the database volume and the network, and prints
`Teardown verified: nothing of the environment is left.`

If the console is gone, run `.\Stop-InspectorEnv.ps1` from `eng\inspector-e2e`.

## Appendix: set up without the scripts

This is what `Start-InspectorEnv.ps1` does, for one client and two instances. Windows PowerShell; run the
Compose commands in `deploy\compose` and the Inspector commands in `eng\inspector-e2e`.

**1. Install the tools** (once): `.\Install-InspectorE2E.ps1`, or `npm install` in `eng\inspector-e2e`.
The Inspector needs Node 22 or newer; the install puts one in `node_modules\.bin\node.cmd`. If the system Node
is older and the Inspector fails with "Cannot find native binding", also run
`npm install --no-save @rolldown/binding-win32-x64-msvc@<version of node_modules\rolldown>`.

**2. Start the server instances**:

```powershell
cd deploy\compose
docker compose --profile postgres -p mcptasks-insp up --build --wait        # app1 on 18081, app2 on 18082
# optional third instance (if the command exits with 1, run it a second time):
docker compose --profile postgres -p mcptasks-insp up --wait --no-recreate --scale app-extra=1
docker compose --profile postgres -p mcptasks-insp port --index 1 app-extra 8080   # shows its port
```

Check that an instance is ready: open `http://127.0.0.1:18081/health/ready` (answer 200).

**3. Write one Inspector configuration per client**, for example `client-1.json` (UTF-8 without a byte-order
mark; add one entry per instance, with the replica's port if you started it):

```json
{
  "mcpServers": {
    "app1": { "type": "http", "url": "http://127.0.0.1:18081/mcp", "protocolEra": "modern",
              "headers": { "X-Sample-Owner": "client-1" } },
    "app2": { "type": "http", "url": "http://127.0.0.1:18082/mcp", "protocolEra": "modern",
              "headers": { "X-Sample-Owner": "client-1" } }
  }
}
```

The header `X-Sample-Owner` is the client's identity; use a different value (`client-2`) in the second client's file.

**4. Start one Inspector per client**, each with its own ports and a token of your choice (letters and digits):

```powershell
$env:CLIENT_PORT = '6310'; $env:MCP_SANDBOX_PORT = '6311'; $env:MCP_APP_ORIGIN_PORT = '6312'
$env:MCP_AUTO_OPEN_ENABLED = 'false'; $env:MCP_INSPECTOR_API_TOKEN = 'replace-with-a-random-string-0123456789'
.\node_modules\.bin\node.cmd .\node_modules\@modelcontextprotocol\inspector\clients\launcher\build\index.js --web --config client-1.json
```

Leave it running; for a second client open another PowerShell window and use ports 6320 to 6322, another
token and `client-2.json`.

**5. Open it**: `http://127.0.0.1:6310?MCP_INSPECTOR_API_TOKEN=<your token>`. On the **Servers** tab, switch on
the server (the toggle next to its name). Then continue with [M1](#m1-connect).

**6. Tear down**: stop the Inspector processes (Ctrl+C in their windows), then

```powershell
cd deploy\compose
docker compose --profile postgres -p mcptasks-insp down --volumes --remove-orphans
```
