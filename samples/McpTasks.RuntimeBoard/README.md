# McpTasks.RuntimeBoard

An optional **local** dev tool (REF-014): a live web page with the instances of the sample deployment
and the tasks running on each. It is not one of the four packages and not in the solution (build it
with its own project file or Dockerfile), and it references no product assembly: it reads the tables
of architecture §5 with plain SQL.

**Local only.** No authentication, no TLS on the page, bound to `127.0.0.1`. It never writes: its login can
select only the columns it shows, never `request` or `result`.

It watches **PostgreSQL or SQL Server** (REF-034): the local Compose profiles, or an Azure SQL Database
(run the board on your machine, pointed at it; the database firewall must allow your address). Page and API
are identical; the provider is chosen by `MCPTASKS_BOARD_PROVIDER`. The SQL Server connection is always
encrypted (`Encrypt=False` is raised to `True`; the certificate is validated, so Azure SQL needs nothing
more, and only the local container needs `TrustServerCertificate=True`). The Azure SQL path is verified
on a real environment (REF-034 to REF-036).

## Run with Compose

The board has its own Compose profile per database, because Compose starts a service when any of its
profiles is active. Plain `--profile postgres` or `--profile sqlserver` does not start it. One database
profile at a time.

```bash
cd deploy/compose
docker compose --profile postgres --profile board-postgres up --build --wait
docker compose --profile sqlserver --profile board-sqlserver up --build --wait
# open http://127.0.0.1:18090
docker compose --profile sqlserver --profile board-sqlserver down --volumes --remove-orphans   # same profiles as up
```

Host port: `MCPTASKS_BOARD_PORT` (default 18090). The login `mcptasks_board` is created by a
`board-init` job (PostgreSQL) or `board-init-sqlserver` (runs the script below as `sa`); password
`MCPTASKS_BOARD_PASSWORD`, default `board-dev-password`; see `deploy/compose/README.md`.

## Run without containers

```bash
# PostgreSQL
export MCPTASKS_BOARD_CONNECTION="Host=127.0.0.1;Port=15432;Database=mcptasks;Username=mcptasks_board;Password=board-dev-password"
# SQL Server (local container; Azure SQL: Server=<name>.database.windows.net;Database=<db>;User Id=mcptasks_board;Password=<password>)
export MCPTASKS_BOARD_PROVIDER=sqlserver
export MCPTASKS_BOARD_CONNECTION="Server=127.0.0.1,11433;Database=mcptasks;User Id=mcptasks_board;Password=<password>;TrustServerCertificate=True"
dotnet run --project samples/McpTasks.RuntimeBoard      # http://127.0.0.1:18090
```

| Variable | Default | Meaning |
|---|---|---|
| `MCPTASKS_BOARD_PROVIDER` | `postgresql` | `postgresql` or `sqlserver`; anything else stops the start. |
| `MCPTASKS_BOARD_CONNECTION` | required | Connection string of the read-only login, in the format of the chosen driver (Npgsql or Microsoft.Data.SqlClient). |
| `MCPTASKS_BOARD_PORT` | 18090 | Listen port. |
| `MCPTASKS_BOARD_BIND` | `127.0.0.1` | Listen address (the container uses `0.0.0.0`; Compose publishes on 127.0.0.1 only). |

## Endpoints

| Path | Content |
|---|---|
| `/` | The page (one static file, no script libraries, works offline). |
| `GET /api/snapshot` | JSON: leader, queue depth and oldest age, instances, active tasks, last 50 finished, per-minute counts of the last 30 min by outcome, avg/max queue wait and run time of the last 30 min, last 100 events, `error` when the last poll failed. |
| `GET /api/events` | Server-sent events: `history` (the last events, once), `snapshot` (every second), `event` (one per derived event: task claimed, task ended with outcome, instance appeared, instance died). |
| `GET /health` | 200 while the process runs, also when the database is down. |

One poll per second serves every browser (the 30-minute aggregates every fifth poll). A database
error is shown as a banner in the page and the poll goes on. Ages and lease countdowns are computed
by the database clock.

**Dead instances are remembered by the board, not read from the table.** The reaper deletes a dead
instance row as soon as it has no claimed task left (CTL-035, within seconds), so the table hardly
ever shows `state = dead`. The board keeps every instance it has seen. When one turns dead or its row
disappears it stays in the snapshot for 10 minutes, greyed, as `dead` (row still there) or `gone`
(row deleted), with `deadReason` (the row's `dead_reason`, else derived from tasks of that instance
that ended in the last 120 s as `instance_dead` = `expired`, `drained`, `fenced`, else `unknown`) and
`deadForSeconds`, counted from when the board noticed. One `instance_died` event per instance. An
instance that was already dead when the board first saw it, or that died before the board started,
has no event; a dead row still in the table is shown as a lane.

## The read-only login

PostgreSQL: `deploy/compose/board-postgres-init.sql`. SQL Server and Azure SQL Database:
`sql/board-readonly-login.sql`, run once after `migrate`, connected to the task database, by a login that
may create users (the schema owner on Azure SQL; `sa` on the local container). The password is the sqlcmd
variable `BOARD_PASSWORD` (no single quote in it), never a literal in the file:

```bash
sqlcmd -S <server> -d <database> -U <admin> -b -v BOARD_PASSWORD="<password>" -i samples/McpTasks.RuntimeBoard/sql/board-readonly-login.sql
```

It creates the user `mcptasks_board` (Azure SQL: a contained database user with password; SQL Server: a
login and a user), grants `SELECT` on exactly the columns below, and denies `INSERT`, `UPDATE`, `DELETE`
on schema `mcptasks`. Safe to repeat (it resets the password). Not granted: `request`, `answer`, `result`,
`tool_version`, `seq`, `created_at` of `finished_tasks`, `delivered_at`, `delete_after`, any `EXECUTE`.
Selecting one of them fails with "The SELECT permission was denied on the column ..." (error 230); a
write fails with "The INSERT/UPDATE/DELETE permission was denied on the object ..." (error 229).

## Tables and columns read

Granted by the scripts, and no others:

`mcptasks.instances`: instance_id, state, dead_reason, lease_expires_at, claims_15m, labels.
`mcptasks.active_tasks`: task_id, owner_issuer, owner_subject, status, instance_id, tool_name,
status_message (first 200 characters), queued_at, claimed_at, expires_at.
`mcptasks.input_requests`: task_id, answered_at (count of open requests only).
`mcptasks.finished_tasks`: task_id, owner_issuer, owner_subject, instance_id, tool_name, status,
terminal_reason, status_message (200), queued_ms, run_ms, ended_at.
