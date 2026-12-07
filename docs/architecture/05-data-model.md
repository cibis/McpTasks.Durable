# 5 Data model

Four tables in two groups, all in schema `mcptasks`. **Operational** tables hold only queued and
running work and are what every hot statement touches. `finished_tasks` is written once per task
and read only by `tasks/get` for ended tasks.

## Tables

### `instances` (operational)

| Column | Notes |
|---|---|
| `instance_id` | uuid PK, random per process start |
| `state` | `active` \| `dead` |
| `dead_reason` | `expired` \| `fenced` \| `drained` |
| `lease_expires_at` | database clock |
| `claims_15m` | claims in the last 15 min, reported by the heartbeat |
| `labels` | replica, host (diagnostics) |

### `active_tasks` (operational)

| Column | Notes |
|---|---|
| `task_id` | 128-bit random PK (NONCLUSTERED on SQL Server) |
| `owner_issuer`, `owner_subject` | owner scope |
| `status` | `queued` \| `working` \| `input_required` |
| `instance_id` | NULL while queued; **no FK** |
| `tool_name`, `tool_version` | which instances may claim it; `tool_version` also tells the format of `request`: `1` protected, `2` plain JSON (DD-12) |
| `request` | call to run: protected by an `IMcpTaskRequestProtector` when one is in use (for example the Data Protection key ring), otherwise plain JSON (DD-12) |
| `status_message` | written on change, ≤ every 15 s |
| `queued_at`, `claimed_at` | FIFO order, queue wait |
| `created_at`, `expires_at` | TTL |

### `input_requests` (operational)

| Column | Notes |
|---|---|
| `request_id` | PK |
| `task_id` | FK → `active_tasks`, ON DELETE CASCADE |
| `request`, `answer` | payloads |
| `answered_at`, `delivered_at` | first answer wins; delivery claim (F5) |

### `finished_tasks`

| Column | Notes |
|---|---|
| `task_id` | PK |
| `owner_issuer`, `owner_subject` | owner scope |
| `instance_id` | the instance that ran it, if any |
| `tool_name` | |
| `status` | `completed` \| `failed` \| `cancelled` |
| `terminal_reason` | `tool_error` · `instance_dead` · `drained` · `fenced` · `ttl` · `input_timeout` |
| `status_message` | carries the reason to clients |
| `created_at`, `queued_ms`, `run_ms`, `ended_at` | timings |
| `result` | payload, ≤ 1 MiB |
| `result_expires_at` | protocol TTL; for a task moved for `ttl`, one more TTL after the move, never later than `delete_after` (STO-013) |
| `delete_after` | `ended_at + max(TTL, retention)` |

The model deliberately has no signal columns, no row version, no `stopping` state, no foreign key
from `active_tasks` to `instances` and no history tables.

## 5.1 Why they are not needed

| Not in the model | Why nothing is lost |
|---|---|
| Signal columns (a pending-signal flag and sequence) | The instance loop finds answers by joining its own rows to `input_requests` where `answered_at` is set and `delivered_at` is not. The delivery claim still makes delivery exactly-once. Answers no longer write the hot row and the column is not indexed, so status updates can be HOT updates. |
| `row_version` | No two writers change an active row's non-terminal state at once: the claimer holds the row lock (`SKIP LOCKED`), the owner's writes are fenced by `instance_id`, and every terminal change is the first-delete-wins move. |
| `stopping` state | A draining instance stops calling claim; it knows locally. It keeps heartbeating, so nobody reaps it. |
| FK to `instances` | The claim checks its own active row under a share lock, and the reaper moves every claimed task whose owner has no active row, dead or missing. Without the key the claim takes no extra row lock. |
| History and audit tables | DD-7. |

## 5.2 Ending a task is a move

Every terminal transition (result from the owner, cancel from any instance, reaper, drain, TTL
check, input timeout) uses the same statement with a different filter. The first delete wins; a
later attempt deletes zero rows and writes nothing.

```sql
-- PostgreSQL
WITH moved AS (
  DELETE FROM mcptasks.active_tasks
  WHERE task_id = @id
    -- the running owner also adds: AND instance_id = @me
  RETURNING task_id, owner_issuer, owner_subject, instance_id, tool_name,
            created_at, queued_at, claimed_at, expires_at)
INSERT INTO mcptasks.finished_tasks
  (task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
   status_message, created_at, queued_ms, run_ms, ended_at, result, result_expires_at, delete_after)
SELECT task_id, owner_issuer, owner_subject, instance_id, tool_name, @status, @reason,
       @message, created_at,
       extract(epoch FROM coalesce(claimed_at, now()) - queued_at) * 1000,
       extract(epoch FROM now() - claimed_at) * 1000,
       now(), @result, expires_at, now() + greatest(@ttl, @retention)
FROM moved;
-- input_requests rows go with the task (ON DELETE CASCADE).
-- 0 rows deleted → another writer ended the task first; nothing is written.
```

```sql
-- SQL Server: one statement too. OUTPUT … INTO needs a target with no foreign keys,
-- triggers or CHECK constraints, so finished_tasks must stay without them (schema test).
-- It ends with OPTION (LOOP JOIN) so the cascade seeks a task's input requests instead of locking
-- them all. The cascade still takes key-range locks: a move beside a reaper batch, or two reapers
-- at once, can deadlock; the next attempt or tick does the work.
DELETE FROM mcptasks.active_tasks
OUTPUT deleted.task_id, deleted.owner_issuer, deleted.owner_subject, deleted.instance_id,
       deleted.tool_name, @status, @reason, @message, deleted.created_at,
       DATEDIFF_BIG(millisecond, deleted.queued_at, COALESCE(deleted.claimed_at, SYSUTCDATETIME())),
       DATEDIFF_BIG(millisecond, deleted.claimed_at, SYSUTCDATETIME()),
       SYSUTCDATETIME(), @result, deleted.expires_at, DATEADD(second, @keep_s, SYSUTCDATETIME())
INTO mcptasks.finished_tasks
       (task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
        status_message, created_at, queued_ms, run_ms, ended_at, result, result_expires_at, delete_after)
WHERE task_id = @id    -- the running owner also adds: AND instance_id = @me
OPTION (LOOP JOIN);
```

## 5.3 Reading a task

`tasks/get` reads `active_tasks` first and `finished_tasks` second, both with the owner filter.
Because the move is one statement, a task is always in exactly one table, and reading active first
means a task that ends between the two reads is found in the second. The finished read checks
`result_expires_at > now()`. Neither found → "not found" (−32602), the same answer as for another
owner's task. On SQL Server, read-committed snapshot isolation is required so neither read waits on
a move in progress.

## 5.4 Indexes

```sql
CREATE INDEX ix_active_queue    ON mcptasks.active_tasks (queued_at) WHERE status = 'queued';          -- claim, queue depth
CREATE INDEX ix_active_owner_q  ON mcptasks.active_tasks (owner_issuer, owner_subject)
                                   WHERE status = 'queued';                                            -- per-owner cap
CREATE INDEX ix_active_instance ON mcptasks.active_tasks (instance_id) WHERE instance_id IS NOT NULL;  -- instance loop, reaper sweep
CREATE INDEX ix_active_expires  ON mcptasks.active_tasks (expires_at);                                 -- TTL
CREATE INDEX ix_input_pending   ON mcptasks.input_requests (task_id)
                                   WHERE answered_at IS NOT NULL AND delivered_at IS NULL;             -- pending answers
CREATE INDEX ix_input_task      ON mcptasks.input_requests (task_id);                                 -- cascade delete
CREATE INDEX ix_finished_delete ON mcptasks.finished_tasks (delete_after);                             -- cleaner
```

On SQL Server these are filtered indexes with the same literal predicates (usable by
parameterised queries). Differences: the random `task_id` is a NONCLUSTERED PK, each table is
clustered on a sequential key (§5.5), and `ix_active_queue` adds `INCLUDE (tool_name)` and
`OPTIMIZE_FOR_SEQUENTIAL_KEY = ON` because every insert lands on its last page.
`ix_finished_delete` exists beside the clustered `(delete_after, seq)`.

## 5.5 Table tuning for queue churn (L4)

Each task inserts a row, updates it at claim and deletes it at the end. Each provider pays for that
churn differently, so each has its own settings in the schema scripts.

### PostgreSQL

Dead row versions build up at the head of the queue and slow every claim unless vacuum keeps pace.

```sql
ALTER TABLE mcptasks.active_tasks SET (
  fillfactor = 70,                         -- room for HOT updates of status_message
  autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 1000,
  autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 1000,
  autovacuum_vacuum_cost_delay = 0);
ALTER TABLE mcptasks.input_requests SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 500);
ALTER ROLE mcptasks_app SET idle_in_transaction_session_timeout = '10s';
```

Vacuum removes only versions older than the oldest open transaction in the cluster (a long report
query, an idle transaction, a lagging replica with `hot_standby_feedback`). The library exports the
oldest transaction age and the dead-row count of `active_tasks` (§12); the deployment guide
recommends a dedicated database or cluster for task state.

### SQL Server

Readers must never block on the queue, random keys must not split pages, bulk moves must not
escalate to table locks.

```sql
ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON;          -- required; checked at startup
ALTER DATABASE CURRENT SET ACCELERATED_DATABASE_RECOVERY = ON;  -- shorter recovery after failover

CREATE TABLE mcptasks.active_tasks (
  seq     bigint IDENTITY NOT NULL,
  task_id uniqueidentifier NOT NULL CONSTRAINT pk_active_tasks PRIMARY KEY NONCLUSTERED,
  ...);
CREATE UNIQUE CLUSTERED INDEX cx_active_tasks ON mcptasks.active_tasks (seq);
CREATE INDEX ix_active_queue ON mcptasks.active_tasks (queued_at) INCLUDE (tool_name)
  WHERE status = 'queued' WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);

CREATE TABLE mcptasks.finished_tasks (
  seq     bigint IDENTITY NOT NULL,
  task_id uniqueidentifier NOT NULL CONSTRAINT pk_finished_tasks PRIMARY KEY NONCLUSTERED,
  ...);                                    -- no FKs, triggers or CHECKs (OUTPUT INTO)
CREATE CLUSTERED INDEX cx_finished_tasks ON mcptasks.finished_tasks (delete_after, seq);
```

- **Session settings.** Every library connection runs `SET XACT_ABORT ON`. Control connections add
  `SET LOCK_TIMEOUT 2000` and `SET DEADLOCK_PRIORITY HIGH`.
- **Times** are `datetime2(6)` in UTC.
- **Lock escalation** happens at about 5 000 locks per statement. Reaper moves run in batches of
  500, cleaner deletes in batches of 1 000, and `active_tasks`, `input_requests` and
  `finished_tasks` have `ALTER TABLE … SET (LOCK_ESCALATION = DISABLE)`: batch sizes are not
  enough, because the claim also locks deleted, not yet cleaned rows at the head of
  `ix_active_queue`.
- **Version store.** A long transaction grows the version store (tempdb, or the user database with
  ADR). The library exports version store size and oldest active transaction age (§12).
- **Partitioning.** Above 500 000 tasks/day, partition `finished_tasks` by day on `delete_after` and
  remove old days with `TRUNCATE TABLE … WITH (PARTITIONS (…))`.
