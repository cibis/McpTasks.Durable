# 9 Load model and capacity

The two items that could dominate the statement mix, status writes and polling of queued tasks, scale
with how often something changes rather than with time.

## 9.1 Reference scenario

20 instances × 50 running slots = 1 000 running tasks, 5-minute mean duration (3.3 tasks/s), steady
backlog of 2 000 queued tasks (~10-minute wait), clients that follow `pollInterval`.

| Statements per second | Expected |
|---|---|
| Status-message writes | 67 |
| `tasks/get` on queued tasks | 67 |
| `tasks/get` on running tasks | 277 |
| Owner poll (+ answers) | 40 |
| Claims | 20 |
| Enqueue + move | 7 |
| Heartbeats | 4 |
| **Total** | **482** |

Computed from the defaults in §10, not measured; load test L1 replaces these numbers with
measurements. Running-task polling is ~83 polls over a 5-minute task.

## 9.2 Cost of one task

| Step | Statements | Notes |
|---|---|---|
| Admission + enqueue | 1 count + 1 insert | Count on the per-owner partial index; fleet numbers cached. |
| Claim | ~1/16 of a transaction | Batched up to 16 tasks. |
| Status messages | state changes + ≤ d ÷ 15 s | HOT updates. |
| Polling while queued | wait ÷ (5 to 30 s) | Reads by primary key. |
| Polling while running | ~83 for a 5-minute task | 1 s, then 2 s, then 5 s. |
| Each question | insert + answer + delivery claim | No write to the task row. |
| Move | 1 | Delete plus insert in one statement. |
| Cleanup | 1/1 000 of a batch | Leader only. |

Per instance, independent of task count: one heartbeat every 5 s, the instance-loop poll twice a
second plus a claim while slots are free, two admission-statistics queries every 5 s. Per fleet: one
reaper scan every 5 s and one cleaner run a minute.

## 9.3 Expected envelope

Estimate, to be confirmed by L1. A single well-tuned primary with 8–16 vCPUs should handle up to
~5 000 concurrent running tasks and ~50 new tasks/s with p99 claim and read latency under 20 ms.
Very short tools (< 1 s) at hundreds per second are a poor fit: ~6 writes per task and up to a second
of pick-up delay. Past the envelope, the levers in order: longer `pollInterval`, a larger primary,
partitioning `finished_tasks`, then the v1.x signal bus and status cache.

## 9.4 Connection budget

```
instances × (MainPoolMax + 3) + reserve ≤ max_connections
```

The 3 are the heartbeat, instance-loop and leader connections. Example: 20 × (20 + 3) = 460 plus a
reserve of 40 fits `max_connections = 500`. Above that, put the main pool behind PgBouncer in
transaction mode (Npgsql automatic preparation off, or PgBouncer 1.21+ with
`max_prepared_statements`) and keep the control connections direct.

**SQL Server.** Connections are cheap, but every running statement holds a worker thread, and Azure
SQL tiers cap concurrent workers and sessions. Check the tier's limits against
instances × (`MainPoolMax` + 3). Set `Max Pool Size` on the main connection string to `MainPoolMax`.
