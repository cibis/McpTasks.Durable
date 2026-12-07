# DD-7 · Finished tasks are kept until their TTL

## Decision
A task that ends moves to one table, `finished_tasks`, holding status, reason, timings and result.
Each row is deleted at `ended_at + max(task TTL, FinishedRetention)`; the retention defaults to the
TTL (24 h) and may be set up to 30 days. There is no separate history, results or input-request
audit table.

## Why
Separate history, result and audit tables would need clocks of their own. Long-term audit is an
application concern; the library's job is to serve `tasks/get` until the TTL, and for a
task that the library ended because its TTL passed (`ttl`), for one more TTL after that move, so the
client can see why (STO-013). One table means one insert per move, one cleaner and less storage
under load.

## Consequences
Audit and billing use the terminal-task callback (runs after the move commits; best effort) or an
export job that reads `finished_tasks` by `ended_at` within the retention window (reliable). Rows
past `result_expires_at` are invisible to the protocol.

## Revisit when
Several teams build the same export job; then ship it in v1.x.
