# Docker Compose

The local reference deployment and the system under test of `tests/McpTasks.SystemTests` (REF-003).
Two profiles with the same topology: `postgres` and `sqlserver`. Both run without a broker, in
polling mode; there is no Service Bus profile (it is Azure only).

**For local use and tests only:** development passwords, no verified TLS, no authentication (the
caller names itself), keys stored unencrypted. Ports are bound to 127.0.0.1.

```bash
cd deploy/compose
docker compose --profile postgres up --build --wait     # returns when both apps are ready
docker compose --profile postgres down --volumes        # removes the database too

docker compose --profile sqlserver up --build --wait
docker compose --profile sqlserver down --volumes
```

Always pass the profile, also to `down`, `ps` and `logs`. Run **one profile at a time** in a
project: both publish the apps and Toxiproxy on the same host ports. The server's configuration,
tools, logs and metrics: `samples/McpTasks.Sample.Server/README.md`; they are the same on both.

The commands below name the `postgres` services. For SQL Server use `--profile sqlserver` and the
service names with the suffix `-sqlserver`; everything else that differs is under
[The sqlserver profile](#the-sqlserver-profile).

## Services

| Service | Host address | What it is |
|---|---|---|
| `db` | `127.0.0.1:15432` | PostgreSQL 17, database `mcptasks`, volume `db-data`. Owner `mcptasks_owner` / `owner-dev-password` (superuser); application role `mcptasks_app` / `app-dev-password`, created by `postgres-init.sql` on the first start. |
| `migrate` | — | Runs `/app/mcp-server migrate` as the owner, then exits. The apps start after it succeeded. |
| `app1` | `http://127.0.0.1:18081` | Server, instance name `app1`. Reaches the database **through Toxiproxy**. |
| `app2` | `http://127.0.0.1:18082` | Server, instance name `app2`. Reaches the database directly. |
| `app-extra` | random port | No replicas unless asked for; direct to the database. |
| `toxiproxy` | `http://127.0.0.1:18474` (API) | In both profiles. Proxy `postgres`: `toxiproxy:5432` to `db:5432`; proxy `sqlserver`: `toxiproxy:1433` to `db-sqlserver:1433` (`toxiproxy.json`). Both are listed in either profile; only the active one has a database behind it. |

## Variables

| Variable | Default | Meaning |
|---|---|---|
| `MCPTASKS_PROJECT` | `mcptasks` | Compose project name (or `-p`). |
| `MCPTASKS_APP1_PORT`, `MCPTASKS_APP2_PORT`, `MCPTASKS_TOXIPROXY_PORT` | 18081, 18082, 18474 | Host ports. Change them and the database port to run a second project beside the first. |
| `MCPTASKS_DB_PORT` | 15432; `sqlserver`: 11433 | Host port of the database. |
| `MCPTASKS_APP_ENV_FILE` | `./app.env` (optional) | Extra settings for `migrate` and every app, one `Name=value` per line. |
| `MCPTASKS_GRACE_SECONDS` | 45 | Stop timeout of the apps and `Tasks__TerminationGracePeriodSeconds`. |
| `MCPTASKS_DB_CPUS` | 0 (no limit) | CPU limit of the database of either profile, to saturate it more easily (LT-L2). |
| `MCPTASKS_DB_MAX_CONNECTIONS` | 300 | `postgres` only: `max_connections`; each instance needs `MainPoolMax` + 3. |
| `MCPTASKS_OWNER_PASSWORD`, `MCPTASKS_APP_PASSWORD` | `postgres`: `owner-dev-password`, `app-dev-password`; `sqlserver`: `Owner-dev-password1`, `App-dev-password1` | Applied when the database volume is first created. |
| `MCPTASKS_SQLSERVER_SA_PASSWORD` | `Sa-dev-password1` | `sqlserver` only: password of `sa`, set when the volume is first created. |
| `MCPTASKS_SQLSERVER_MEMORY_MB` | 2048 | `sqlserver` only: memory limit of the SQL Server process. |
| `MCPTASKS_POSTGRES_IMAGE`, `MCPTASKS_SQLSERVER_IMAGE`, `MCPTASKS_TOXIPROXY_IMAGE`, `MCPTASKS_SERVER_IMAGE` | `postgres:17`, `mcr.microsoft.com/mssql/server:2022-latest`, `ghcr.io/shopify/toxiproxy:2.12.0`, `mcptasks-sample-server:local` | Images. `postgres:18` and later need another volume path. |
| `MCPTASKS_KEYCLOAK_PORT`, `MCPTASKS_KEYCLOAK_IMAGE`, `MCPTASKS_KEYCLOAK_ADMIN_PASSWORD` | 18180, `quay.io/keycloak/keycloak:26.8.2`, `Kc-Admin-Throwaway-1` | Profile `auth` only ([below](#real-identity-provider-profile-auth-ref-029-to-ref-032)). |

SQL Server passwords must meet its password policy (at least 8 characters from three of: upper
case, lower case, digits, others). Do not use `'`, `;`, quotes or `$` in any of these passwords.

### Changing server options

```bash
printf 'Tasks__LeaseSeconds=30\nTasks__SelfFenceAfterSeconds=15\n' > /tmp/fast.env
MCPTASKS_APP_ENV_FILE=/tmp/fast.env docker compose --profile postgres up --wait
```

- A relative path is relative to `deploy/compose`.
- Keep the variable set on every later `up`: without it the containers are recreated with the
  defaults. `stop`, `start`, `kill`, `pause` do not recreate.
- A value the compose file sets itself wins over the file: connection strings, `Tasks__Provider`,
  `Tasks__TerminationGracePeriodSeconds` (use `MCPTASKS_GRACE_SECONDS`), `Sample__*`.
- For anything else, add a second compose file with `-f`.

## Stopping, crashing, partitioning

| Intent | Command | What happens |
|---|---|---|
| Planned stop (preStop, then drain) | `docker compose --profile postgres stop app1` | `prestop-entrypoint.sh` runs `mcp-server prestop` (ready turns 503, no new claims, 15 s), then sends SIGTERM. Tasks may finish until the drain deadline (45 − 15 = 30 s after the start); the rest fail as `drained`. **A stop takes about 30 s**, also when idle. The container logs lines starting with `prestop:`. |
| Crash | `… kill app1` | SIGKILL; no preStop. Its running tasks fail as `instance_dead` after the lease and a reaper tick. |
| Back again | `… start app1` | A new instance ID. |
| Pause | `… pause app1`, `… unpause app1` | Past the self-fence time it fences on waking and registers anew. |
| Database restart or outage | `… restart db`, or `… stop db` and `… start db` | Data is kept. The apps stay up. An app *started* while the database is unreachable exits. `start` and `restart` return before the database is healthy. |
| Partition app1 from the database | `POST http://127.0.0.1:18474/proxies/postgres` with `{"enabled":false}`; `true` restores. Toxics (latency, timeout) at `/proxies/postgres/toxics`. | Only app1 is cut off. |

Nothing restarts by itself (`restart: "no"`). The preStop wrapper stands in for a pre-stop hook,
which not every Compose version has; there is no load balancer here, so clients choose an instance
by port.

A shorter stop for tests: set `Tasks__PreStopDelaySeconds` in the env file and lower
`MCPTASKS_GRACE_SECONDS`. The grace period must exceed both that delay and the drain window
(grace − 15 s) with some seconds to spare.

`up` after a change that recreates app containers stops the old ones the same way, so it takes
about 30 s longer.

## More instances (CH-14, CH-15)

```bash
docker compose --profile postgres up --wait --no-recreate --scale app-extra=3
docker compose --profile postgres port --index 2 app-extra 8080     # host port of one replica
docker compose --profile postgres logs app1 app2 app-extra
```

Each replica takes its container host name as instance name. A later `up` without `--scale` removes
the replicas; with `--wait`, Compose 2.27 then ends with exit code 1 and `missing dependency
app-extra` (in either profile) although it has removed them. Run `up --wait` once more.

## Looking into the database

```bash
docker compose --profile postgres exec -T db psql -U mcptasks_owner -d mcptasks -c \
  "select labels::jsonb->>'name' as name, instance_id, state, dead_reason, lease_expires_at from mcptasks.instances"
```

`labels` is a text column holding JSON. The reaper deletes dead rows that have no task left. The
`db` image includes `psql` and `pgbench` for a competing workload (LT-L2). Tables: architecture §5.

## Runtime board (optional, REF-014)

A live local page with the instances and their tasks: `samples/McpTasks.RuntimeBoard/README.md`.
For PostgreSQL and SQL Server. Read-only, no authentication, published on
`127.0.0.1` only. Compose starts a service when any of its profiles is active, so the board has its
own profile per database and plain `--profile postgres` or `--profile sqlserver` does not start it:

```bash
docker compose --profile postgres --profile board-postgres up --build --wait      # http://127.0.0.1:18090
docker compose --profile sqlserver --profile board-sqlserver up --build --wait    # one database profile at a time
```

Pass the same profiles to `down`. Services: `board-init` and `board` (PostgreSQL), `board-init-sqlserver`
and `board-sqlserver`. The init job runs after `migrate` and creates the login `mcptasks_board` with
`SELECT` on the columns the board shows (not `request`, not `result`); on PostgreSQL its sessions are
also read-only, on SQL Server writes are denied (script `samples/McpTasks.RuntimeBoard/sql/board-readonly-login.sql`, run as `sa`).

| Variable | Default | Meaning |
|---|---|---|
| `MCPTASKS_BOARD_PORT` | 18090 | Host port of the board. |
| `MCPTASKS_BOARD_PASSWORD` | `board-dev-password` | Password of `mcptasks_board`. |
| `MCPTASKS_BOARD_IMAGE` | `mcptasks-runtime-board:local` | Image. |

## Real identity provider (profile `auth`, REF-029 to REF-032)

Keycloak 26.8.2 for the authenticated sample (`samples/McpTasks.Sample.Authenticated`), so that real
tokens, a real login and key rotation can be tried locally. Throwaway, dev mode, plain `http` on
`127.0.0.1`. The profile starts only `keycloak`, and neither `postgres` nor `sqlserver` starts it:

```bash
docker compose -p mcptasks-auth --profile auth up --wait         # first start pulls the image, about 1 min
docker compose -p mcptasks-auth --profile auth down --volumes --remove-orphans
```

| Item | Value |
|---|---|
| Host address | `http://127.0.0.1:18180` (`MCPTASKS_KEYCLOAK_PORT`) |
| Issuer / authority | `http://127.0.0.1:18180/realms/mcptasks` (follows the address you call; use it for `Authentication__Authority`) |
| Discovery | `<issuer>/.well-known/openid-configuration`; `S256` listed; `registration_endpoint`; no Client ID Metadata Documents |
| Image | `quay.io/keycloak/keycloak:26.8.2` (`MCPTASKS_KEYCLOAK_IMAGE`) |
| Realm file | `deploy/compose/auth/realm-mcptasks.json`, imported at start; self-contained, mount it at `/opt/keycloak/data/import/` in any other container |
| Admin (realm `master`, client `admin-cli`) | `kc-admin-throwaway` / `Kc-Admin-Throwaway-1` (`MCPTASKS_KEYCLOAK_ADMIN_PASSWORD`) |
| Users | `alice` / `Alice-Throwaway-1`, `bob` / `Bob-Throwaway-1` |
| Clients | `mcp-test-client`: public, authorization code with PKCE S256 required, redirects `http://127.0.0.1/callback` and `http://127.0.0.1/*` (any loopback port), direct access grant on (tests only). `mcp-other-client`: public, direct grant only, tokens for another audience. Anonymous dynamic registration at `<issuer>/clients-registrations/openid-connect`; the anonymous Trusted Hosts policy trusts `localhost`, `127.0.0.1` and `github.com` (client URIs must match; `github.com` only so that the MCP Inspector, whose `client_uri` is on that host, can register; a real deployment must not copy this). |
| Audience | access tokens of `mcp-test-client` and of registered clients carry `aud` `http://127.0.0.1:18200/mcp` (an audience mapper in the realm default scope `mcp-tasks-audience`); `mcp-other-client` gets `http://127.0.0.1:18299/other`. The `resource` parameter is ignored by Keycloak 26.8 (experimental feature `resource-indicators` is off). |
| Scopes | `offline_access` (advertised by Keycloak; standard MCP clients such as the C# SDK request it by default) is an optional scope of `mcp-test-client` and allowed for dynamically registered clients, so a default login works (verified: the login page, not `invalid_scope`). `alice` and `bob` hold the realm role `offline_access`, so the token request then returns an offline refresh token. Other unknown scopes are still `invalid_scope`. |
| Token | lifetime 300 s; claims `iss`, `sub`, `exp`, `aud`, `preferred_username`, `email` |

A token without a browser (tests and smoke only):

```bash
curl -s -X POST http://127.0.0.1:18180/realms/mcptasks/protocol/openid-connect/token \
  -d grant_type=password -d client_id=mcp-test-client -d username=alice -d password=Alice-Throwaway-1
```

Run the sample against it: `samples/McpTasks.Sample.Authenticated/README.md` ("Against the Keycloak
profile"), with `Authentication__ResourceUrl` and `Authentication__Audience` both
`http://127.0.0.1:18200/mcp`. Rotating signing keys and the other facts: `docs/guides/authentication.md`.

Dev mode keeps its data inside the container: every new container imports the realm again, and
`down` discards changes made through the admin API. A new container needs about 30 s to be ready.

## The sqlserver profile

SQL Server 2022 (Developer edition, whose licence terms the profile accepts). Everything above holds
with these differences.

### Services and ports

| Service | Host address | Difference from the `postgres` service |
|---|---|---|
| `db-sqlserver` | `127.0.0.1:11433` | SQL Server, database `mcptasks`, volume `sqlserver-data`. Healthy when every database is online and open. |
| `init-sqlserver` | — | Extra job: runs `sqlserver-init.sql` as `sa` on every `up`, then exits 0. |
| `migrate-sqlserver` | — | As `migrate`; starts after `init-sqlserver` succeeded. |
| `app1-sqlserver` | `http://127.0.0.1:18081` | Instance name `app1`, **through Toxiproxy** (proxy `sqlserver`). |
| `app2-sqlserver` | `http://127.0.0.1:18082` | Instance name `app2`. |
| `app-extra-sqlserver` | random port | As `app-extra`. |

Instance names, the app ports, the `prestop` wrapper and the stop timeout are the same.

### Logins and database settings

| Login (password) | Used by | Rights |
|---|---|---|
| `sa` (`Sa-dev-password1`) | `init-sqlserver`, healthcheck, you | Everything. |
| `mcptasks_owner` (`Owner-dev-password1`) | `migrate-sqlserver` | `db_owner` of `mcptasks`. |
| `mcptasks_server` (`App-dev-password1`) | the apps | Database user in the role `mcptasks_app`; `VIEW SERVER STATE` (for the gauges `db.cleanup_debt` and `db.oldest_xact_age`). |

`mcptasks_app` is a database role here, not a login: the apps log in as `mcptasks_server`.

`init-sqlserver` creates the database, turns on `READ_COMMITTED_SNAPSHOT` and
`ACCELERATED_DATABASE_RECOVERY` (a server refuses to start without the first), creates the logins
and the role, and adds the user to it before the first `migrate`. It changes nothing that exists.

The connection strings use `Encrypt` with `TrustServerCertificate=True` and set
`Application Name` to `app1`, `app2` or `app-extra` (`migrate` for the job). So
`sys.dm_exec_sessions.program_name` tells the instances apart: `app1` for the main pool, and
`app1 (mcptasks-heartbeat)`, `app1 (mcptasks-instance-loop)`, `app1 (mcptasks-leader)` for the
control connections. `host_name` is the container host name (all `app-extra` replicas share the
program name and differ there).

### Querying state

`sqlcmd` is in the database container, and `SQLCMDPASSWORD` there holds the `sa` password:

```bash
docker compose --profile sqlserver exec -T db-sqlserver \
  /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -d mcptasks -I -b -y 0 -Q \
  "SET NOCOUNT ON; SELECT JSON_VALUE(labels, '\$.name') AS name, instance_id, state, dead_reason, lease_expires_at FROM mcptasks.instances"
```

- `-C` trusts the server's certificate; `-I` sets `QUOTED_IDENTIFIER ON`, without which writes to
  tables with filtered indexes fail; `-b` makes an SQL error the exit code.
- For output a program can read, replace `-y 0` with `-h -1 -W -s "|"` (no headers, `|` between
  columns). `sqlcmd` does not accept both.
- `labels` holds JSON; the `\$` above is shell quoting for `$`. Column names are those of
  architecture §5; `uniqueidentifier` values print in upper case with hyphens, while task IDs on the
  wire are 32 hex digits. Times are UTC; compare them with `SYSUTCDATETIME()`.
- In Git Bash on Windows set `MSYS_NO_PATHCONV=1`, or it rewrites `/opt/…` and `/compose/…`.

To see the statements of one instance (CH-04), use an Extended Events session, run with the
`sqlcmd` above. It runs until dropped; a database restart stops it (its definition stays):

```sql
CREATE EVENT SESSION mcptasks_app1 ON SERVER
    ADD EVENT sqlserver.rpc_completed (
        ACTION (sqlserver.client_app_name, sqlserver.client_hostname)
        WHERE sqlserver.like_i_sql_unicode_string(sqlserver.client_app_name, N'app1%')),
    ADD EVENT sqlserver.sql_batch_completed (
        ACTION (sqlserver.client_app_name, sqlserver.client_hostname)
        WHERE sqlserver.like_i_sql_unicode_string(sqlserver.client_app_name, N'app1%'))
    ADD TARGET package0.event_file (SET filename = N'mcptasks_app1.xel', max_file_size = 100)
    WITH (MAX_DISPATCH_LATENCY = 1 SECONDS);
ALTER EVENT SESSION mcptasks_app1 ON SERVER STATE = START;
```

```sql
SELECT x.value('(event/@timestamp)[1]', 'datetime2(3)') AS utc,
       x.value('(event/action[@name="client_app_name"]/value)[1]', 'nvarchar(128)') AS app,
       x.value('(event/data[@name="statement" or @name="batch_text"]/value)[1]', 'nvarchar(max)') AS sql
FROM sys.fn_xe_file_target_read_file(N'mcptasks_app1*.xel', NULL, NULL, NULL)
CROSS APPLY (SELECT CAST(event_data AS xml) AS x) AS e
ORDER BY utc;
```

Reading the XML needs `-I`. `DROP EVENT SESSION mcptasks_app1 ON SERVER;` ends it.

### Stopping, restarting, partitioning the database

| Intent | Command |
|---|---|
| Restart | `docker compose --profile sqlserver restart db-sqlserver` |
| Outage | `… stop db-sqlserver`, wait, `… start db-sqlserver` |
| Wait until usable again | `… up --wait --no-recreate db-sqlserver` |
| Partition app1 | `POST http://127.0.0.1:18474/proxies/sqlserver` with `{"enabled":false}`; `true` restores. Toxics at `/proxies/sqlserver/toxics`. |

A stop is a shutdown of SQL Server and takes a few seconds (the service runs `sqlservr` directly,
without the image's start script). Until the database is healthy again, logins can succeed while
`mcptasks` still cannot be opened. There is no availability group here, so the AG failover of CH-06
cannot be run.

### Limiting CPU and competing load (LT-L2)

`MCPTASKS_DB_CPUS` limits the container, as for PostgreSQL; set it on `up`. There is no `pgbench`:
`sqlserver-load.sh <clients> <seconds>` runs that many `sqlcmd` clients inside the container, each
repeating a CPU-bound query on system views (`MAXDOP 1`, nothing written), and returns when all have
ended:

```bash
docker compose --profile sqlserver exec -T db-sqlserver sh /compose/sqlserver-load.sh 32 600
docker stats --no-stream          # CPU of the database container; 100 % is one core
```

Without a CPU limit, 32 clients load as many cores as the Docker host gives them. To end the load
early, kill its sessions (host name `mcptasks-load`); the script then reports the clients as failed:

```sql
DECLARE @kill nvarchar(max) =
    (SELECT STRING_AGG(CONCAT(N'KILL ', session_id), N';') FROM sys.dm_exec_sessions
     WHERE host_name = N'mcptasks-load');
EXEC (@kill);
```
