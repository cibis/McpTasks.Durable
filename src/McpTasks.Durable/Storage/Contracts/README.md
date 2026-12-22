# Storage contracts

Owner: `storage`. Internal types, visible to the provider packages and unit tests through
`InternalsVisibleTo`.

## Registration

| Contract | Shape | Spec |
|---|---|---|
| `StorageServiceCollectionExtensions` | `AddMcpTasksStorage()` registers `ITaskReader`, `ITaskStatements` and `IControlStatements` (the shared ones); statements registered before the call win. The caller registers the storage provider, `IMcpTasksMetrics`, the options and optionally a `TimeProvider`. | HST-001 |

## Provider contract

| Contract | Shape (prose) | Spec |
|---|---|---|
| `ITaskStorageProvider` | Implemented once per provider package. Exposes: the dialect; a connection factory per plane; startup checks returning `StartupCheckFinding`s (`StartupCheckSeverity` error or warning), never about the schema version; the expected and actual schema version (actual: null only when there is none, may be newer; Hosting alone compares them); `ApplySchemaAsync` (the `migrate` command: configured connection string with a login that may create the schema, all scripts in one transaction, idempotent, no change on a newer schema); `StorageDiagnostics` (`cleanup_debt`, `oldest_xact_age`); a provider name for telemetry; `OpenHeartbeatConnection()` and `Heartbeat(connection, transaction, instanceId, lease, claims15m)`, the synchronous heartbeat open and operation 5; `UtcNowSql`, the database-clock expression for shared statements. `UtcNowSql` and `SubtractSecondsSql` have defaults (below). A control connection carries its limits: the server-side statement timeout and a client-side limit, stated by the provider, on the open and every round trip, without the caller setting a timeout. Schema scripts keep the previous version's statements working (STO-007). | STO-007, STO-030…037, STO-043, STO-044, STO-046 |
| `ConnectionPlane` | enum: `Data` (main pool, 5 s timeout), `Heartbeat` (dedicated, non-pooled), `InstanceLoop`, `Leader` (2 s timeout each). `StatementTimeouts.For(plane, options)` gives the configured value; 5 s and 2 s are the defaults. | STO-032 |
| `ITaskDialect` | Exactly thirteen operations, each one guarantee-carrying statement, async, taking a connection of the right plane: | STO-030 |

The thirteen dialect operations:

| # | Operation | Plane | Returns | Flow |
|---|---|---|---|---|
| 1 | Enqueue | Data | — | §6.2 |
| 2 | Claim (with own-instance share lock) | InstanceLoop | `ClaimResult`: claimed tasks (`task_id`, `request`, `tool_name`, `tool_version`, queued duration: STO-047) or "instance not active" | §6.3 |
| 3 | Move (any-writer or owner variant) | any | moved / already ended | §5.2 |
| 4 | Read (active then finished, owner-filtered) | Data | task snapshot or not found | §5.3 |
| 5 | Heartbeat | Heartbeat | rows updated (0 or 1) | §6.6 |
| 6 | Delivery claim | InstanceLoop or Data | claimed / already delivered | §6.4 |
| 7 | Answer write | Data | written / already answered / task not active | §6.4 |
| 8 | Instance-loop poll | InstanceLoop | own task ids + pending request ids | §6.3 |
| 9 | Admission statistics | InstanceLoop | `QueueStatistics` (STO-039) | §6.1 |
| 10 | Reaper: mark dead | Leader | count | §6.6 |
| 11 | Reaper: sweep (batch) | Leader | `SweepResult`: the moved tasks, with their number per terminal reason (STO-030, STO-050) | §6.6 |
| 12 | Reaper: TTL (batch) | Leader | the moved tasks: `ReapedTask` list (STO-050) | §6.6 |
| 13 | Reaper: delete instance rows | Leader | count | §6.6 |

Operations 11 and 12 store a `failed` finished task with its terminal reason, no status message and
no result (STO-038; `ITaskReader` supplies the message clients see, STO-051). They return one `ReapedTask` for each task the call moved, at most the batch
size, taken from the moving statement itself and returned only after the moves have committed
(STO-050). It carries what the terminal callback needs (HST-031), so the caller reads nothing more.
A call that fails returns nothing, even if its moves committed.

`result_expires_at` is `expires_at` after every move (operation 3 and the sweep) except operation 12.
A task moved for `ttl` is already past that, so operation 12 sets it to the database's now plus the
task's own TTL (`expires_at - created_at`), never later than `delete_after`: clients can read the
outcome for one more TTL (STO-013). The read (operation 4) is the same for every task.

Shared statements (written once, not in the dialect). In `ITaskStatements`, on a data connection;
consumers are execution and protocol:

| Method | Does | Spec |
|---|---|---|
| `CountQueuedTasksAsync` | the number of this owner's `queued` tasks, for the per-owner admission limit | STO-027 |
| `ReadOutstandingInputRequestsAsync` | the unanswered input requests of this owner's active task (`OutstandingInputRequest`); used by `ITaskReader` | STO-024 |
| `InsertInputRequestAsync` | owner-fenced: sets `input_required` and inserts the request; false if not owned | STO-018 |
| `UpdateStatusAsync` | owner-fenced: status message, and status if given (never `Queued`) | STO-017 |
| `RequeueTaskAsync(connection, taskId, instanceId, token)` → `Task<bool>` | returns a claimed, never started task to the queue: only a `working` task of this instance with no input request becomes `queued` with `instance_id` and `claimed_at` NULL (`queued_at` and the rest kept); true if a row changed, false (nothing changed) otherwise; never touches finished tasks | STO-060 |
| `ReadAnswerAsync` | the answer of a delivered request, or null | STO-019 |
| `ReadEndedTaskAsync` | `EndedTaskSummary` of a finished task, for the terminal callback | STO-019 |

In `IControlStatements`, on a control connection; consumer is control-plane. The first two are
synchronous and take no cancellation token (STO-043). None sets a command timeout: the connection's
limits apply (STO-046).

| Method | Plane | Does | Spec |
|---|---|---|---|
| `Register(connection, instanceId, lease, labels)` | Heartbeat | inserts the `active` row and sets its lease through operation 5, in one transaction; throws and leaves no row on failure | STO-040 |
| `MarkDead(connection, instanceId, reason)` | Heartbeat | `dead` with the reason, only while `active`; no matching row is not an error | STO-041 |
| `IsLeaderAsync(connection, instanceId, token)` | Leader | leader check: true only if this is the lowest `instance_id` among `active` rows with an unexpired lease (database clock); no lock, no write | STO-045 |
| `DeleteDueFinishedTasksAsync(connection, batchSize, token)` | Leader | cleaner delete: one batch past `delete_after`, at most 1 000; returns the count | STO-034, STO-042 |
| `CountDueFinishedTasksAsync(connection, token)` | Leader | cleaner backlog: finished tasks past `delete_after`, counted up to 500 000 (that value means that many or more); writes nothing | STO-048 |
| `ReadLiveInstancesAsync(connection, token)` | Leader | `LiveInstances`: the `active` rows with an unexpired lease (`InstanceLease`: id, lease end) in the database's order of `instance_id`, the leader (the first; null when none, the rule of `IsLeaderAsync`), the database's now | STO-056 |
| `ReadUnfinishedTasksAsync(connection, after, batchSize, token)` | Leader | `UnfinishedTasksPage`: active tasks of any owner after `after` (all when null) in the database's order of `task_id`, at most `batchSize` (1…1 000, otherwise `ArgumentOutOfRangeException`); a short page is the last; the database's now | STO-057 |
| `ReadUnfinishedTaskAsync(connection, taskId, token)` | Leader | the task's active row as `UnfinishedTask` (id, tool name, `IsQueued`, `expires_at`), any owner; null when it has none | STO-058 |
| `ReadEarliestDeleteAfterAsync(connection, token)` | Leader | `EarliestDeleteAfter`: the earliest `delete_after` of the finished tasks, past or future (null when none), and the database's now | STO-059 |
| `ReadStaleQueuedToolsAsync(connection, minAge, token)` | Leader | `StaleQueuedTools`: the distinct tool names of the queued active tasks queued at least `minAge` ago on the database clock, in a stable order (empty when none), and the database's now; `minAge` is whole seconds 1…3 600, otherwise `ArgumentOutOfRangeException`; uses the claim index | STO-061 |

The last five are the reads of the scheduled leader (broker mode). They take no lock and write
nothing; the four that carry the database's now let the caller turn database times into delays
without its own wall clock (STO-016).

### Cancelling a shared statement

An asynchronous shared statement checks its token before each round trip (a transaction's begin and
commit included) and throws `OperationCanceledException` there, rolling back an open transaction. It
never hands the token to the driver, so a round trip already under way is **not interrupted**: it ends
with its result, or with the connection's limits and the driver's exception. That exception is not
translated and is not always a `DbException`: a driver that closed the connection itself, because the
server stopped answering, may throw `InvalidOperationException` (SqlClient's asynchronous non-query
does). A caller does not catch only `DbException` for a database failure. A caller that waits for a
cancelled call allows for those limits (control connections: STO-046 and the provider's spec; data
connections: `DataStatementTimeout`, then the client's own wait). Reason: on SqlClient a cancelled
command waits for the server to confirm, and its command timeout no longer applies (STO-049).
This is about shared statements only; a provider limits its own cancelled calls.

### What shared statements require of a provider's schema

A provider's schema and driver must satisfy what the shared SQL does; a change here can break a
provider without breaking the build.

| Shared statements do | So the provider's schema and driver |
|---|---|
| bind `task_id`, `request_id`, `instance_id` as `DbType.Guid` and read them back as `Guid` | store them in the type that parameter compares with without conversion (SQL-005) |
| read time columns (`ended_at`, `lease_expires_at`, `expires_at`, `delete_after`) and `UtcNowSql` with `GetDateTime` and take the value as UTC | return them as `DateTime` (on SqlClient a `datetimeoffset` column throws) |
| bind text as `DbType.String` and payloads as `DbType.Binary`; read payloads as `byte[]` | accept those types for the text, JSON (`labels`) and binary columns |
| read `queued_ms`, `run_ms` and counts through `Convert` | may use any integer type |
| name parameters `@name`, limit rows with `OFFSET … FETCH`, read the clock through `UtcNowSql` | accept that syntax |
| filter by owner with `=`, and again with `.` appended to both sides through `CONCAT`, so that trailing spaces count also where `=` ignores them (STO-024, STO-027) | accept `CONCAT`, index the owner columns for the plain `=`, and compare them case-sensitively by code point |

A shared statement that compares owner text never relies on `=` alone.

## Synchronous heartbeat

A starved thread pool delays the completion of asynchronous driver calls, so the heartbeat thread
uses `ITaskStorageProvider.OpenHeartbeatConnection()`, `ITaskStorageProvider.Heartbeat(…)` (operation
5; pass a null transaction) and the two synchronous statements above. A synchronous call blocks its
thread until it returns or times out: a caller that must keep watching a clock meanwhile (CTL-013)
makes the call on another dedicated thread.

## Provider member defaults

| Member | Default | A provider |
|---|---|---|
| `UtcNowSql` | `CURRENT_TIMESTAMP` | overrides it where that is not comparable with UTC columns (SQL Server: server local time) |
| `SubtractSecondsSql(timeSql, secondsParameter)` | `(<time> - <param> * INTERVAL '1 second')` (PostgreSQL) | overrides it where that is not valid (SQL Server: `DATEADD(second, -<param>, <time>)`) (STO-061) |

Every other member has no default: a provider, or a test double, implements it.

## Task vocabulary

| Contract | Shape | Spec |
|---|---|---|
| `ActiveTaskStatus` | enum `Queued`, `Working`, `InputRequired` | STO-004 |
| `InstanceState`, `InstanceDeadReason` | enums `Active`, `Dead`; `Expired`, `Fenced`, `Drained` | STO-001 |
| `StoredValues` | column text of the status, state and reason enums, both directions | STO-001, STO-004 |
| `StorageIds` | new `task_id` (128 random bits) and `instance_id` (random uuid) | STO-005 |
| `ActiveTaskRow`, `FinishedTaskRow`, `InputRequestRow`, `InstanceRow` | records mirroring §5 columns | STO-001 |
| `NewTask` | enqueue input: task id, owner, tool name and version, request, TTL | §6.2 |
| `ClaimedTask`, `ClaimResult` | task id, decrypted-later request bytes, tool name, tool version, and `QueuedFor` (optional init property: claim time minus `queued_at` on the database clock, never negative; null when the provider does not report it, not zero); whether the instance row was active | §6.3, STO-047 |
| `QueueStatistics` | `Depth` (queued tasks), `OldestQueuedAge` (database clock; null when none is queued), `Claims15mSum` (Σ `claims_15m` over instances in state `active`, expired leases included), `ClaimsInWindow` (claims in the 15-minute window; always equal to `Claims15mSum`), `ReadAt` (database clock) | §6.1, STO-039 |
| `MoveRequest`, `MoveOutcome` | task id, status, reason, message, result, owner instance id (set = owner variant), task TTL, finished retention; moved / already ended | §5.2 |
| `TaskSnapshot` (`ActiveTaskSnapshot`, `FinishedTaskSnapshot`) | the row the read found, with `CreatedAt`, the derived `LastUpdatedAt` and `Ttl`; an active one carries `InputRequests` (set by the reader, empty from the dialect) and `RunningTime` (set by the dialect read: database now minus claim time; null while queued); a finished one carries `ResultLifetimeRemaining` (database clock), without which it is not cached | §5.3, STO-021, STO-024, STO-025, STO-026 |
| `OutstandingInputRequest` | request id (the client's input request key) and payload of an unanswered request | STO-024 |
| `EndedTaskSummary` | owner, tool name, queued and run durations, end time | STO-019, STO-050 |
| `ReapedTask` | a task moved by operation 11 or 12: task id, terminal reason, `Ended` (`EndedTaskSummary`), and `InstanceId` (optional init property: the instance that owned the task when it was moved, so that it can be told; null when it had none or the provider does not report it); its status is always `failed` | STO-050, STO-055 |
| `InstancePollRow` | own task id + pending request id, if any | §6.3 |
| `DeliveryClaimOutcome`, `AnswerWriteOutcome` | outcomes of operations 6 and 7 | §6.4 |
| `ReaperMoveRequest` | batch size (the most one call moves; the caller asks at most 500, a provider need not clamp), task TTL, finished retention (operations 11, 12); no status message or result | §6.6, STO-034, STO-038 |
| `SweepResult` | outcome of operation 11: `Tasks` (the moved tasks) and, computed from them, `InstanceDead`, `Fenced`, `Drained` (number with each terminal reason) and `Total` | STO-030, STO-038, STO-050 |

## Read path

| Contract | Shape | Spec |
|---|---|---|
| `ITaskReader` | `GetAsync(taskId, ownerIssuer, ownerSubject, cancellationToken)`: the finished-task cache, then the dialect read, then, for an input required task, its outstanding input requests. Null when not found. A failed task always has a status message: the stored one, or else the text of its terminal reason. | STO-014…025, STO-051 |
| `FailedStatusMessages` | the fixed status message per terminal reason (`For(reason)` and one constant each), given by the reader for a failed task that stored none. Never stored; the dialect read returns the column as it is, so a provider has nothing to do. | STO-051 |
| `FinishedTaskCacheLimits` | cache bound: 64 MiB total, an entry costs its result length plus 1 KiB | STO-020 |
