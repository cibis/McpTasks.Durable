# DD-8 · Overload must never look like death

## Decision
The control plane is isolated from request handling and tools. The heartbeat and watchdog run on a
dedicated thread with their own non-pooled connection. The instance loop and the leader duties each
have their own connection. Control statements have a 2 s timeout; data statements 5 s (server-side
`statement_timeout` on PostgreSQL; command timeout with `SET XACT_ABORT ON` and `SET LOCK_TIMEOUT`
on SQL Server, where control connections also run with `DEADLOCK_PRIORITY HIGH`).

## Why
If heartbeats, polls, claims, `tasks/get` and tools shared one pool and the .NET thread pool, a
saturated database or an exhausted pool would make heartbeats miss; after 75 s the instance would
fence itself and fail all its running tasks. Clients are told they may resubmit, which adds load.
Overload would become a mass failure.

## Consequences
Under overload the data plane slows, times out and refuses new calls with a retryable error, while
heartbeats keep succeeding. An instance fences only when the database is unreachable from it — the
case self-fencing exists for. Three extra connections per instance enter the connection budget (§9.4).

## Revisit when
LT-L2 shows heartbeat p99 above 1 s with the database at 95 % CPU; then add a database-side
priority: a separate role with its own limits on PostgreSQL, a Resource Governor workload group on
SQL Server.
