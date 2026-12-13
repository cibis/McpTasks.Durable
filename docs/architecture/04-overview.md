# 4 Architecture overview

The library is a NuGet package that plugs into the user's own MCP server. Tools run inside the
user's process, on whichever instance claims them. The shared component is the database
(PostgreSQL or SQL Server). In polling mode **instances never talk to each other**; all coordination
goes through the queue, conditional writes and owner-scoped polling. In broker mode (optional) a signal broker carries work wake-ups, cancel, answer and end signals and the
leader channel instead of the polling, and the leader runs on timers instead of a 5 s cycle (DD-14, DD-15). The
database stays the only source of truth: every guarantee is a conditional write, and the broker only says when to look.

```
MCP clients ── tools/call · tasks/get · tasks/update · tasks/cancel
      │
Load balancer (round-robin, no sticky sessions)
      │
Instance A … N (same binary, same configuration)
 ├─ DATA PLANE (main connection pool)          ├─ CONTROL PLANE (own threads + connections)
 │   WithDurableTasks pipeline                 │   Heartbeat + self-fence watchdog (5 s, dedicated thread)
 │   tools/call → admission → enqueue          │   Instance loop (500 ms): poll own rows + answers, claim
 │   tasks/get · update · cancel               │   Leader duties (lowest active ID): reaper 5 s, cleaner 60 s
 │   per-owner rate limit, pollInterval        │
 │   Executor + cancellation registry          │
      │
PostgreSQL or SQL Server — the only source of truth (signal broker optional: wake-ups and signals only)
   operational: instances · active_tasks · input_requests   ──atomic move──►   finished_tasks
```

Request handling and tools share the main pool; heartbeat, polling and claiming have their own
threads and connections, so a busy database slows requests but does not stop heartbeats. Leader
duties run on one instance at a time; their statements are conditional, so two leaders for a
moment do no harm.

## 4.1 Components per instance

| Component | Plane | Responsibility | Module |
|---|---|---|---|
| `WithDurableTasks` pipeline | Data | The SDK's `WithTasks` over the library's `IMcpTaskStore`, plus two `tools/call` filters (DD-9). Runs admission, stores each accepted call as a queued task and replies at once; the SDK's `tasks/get`, `tasks/update` and `tasks/cancel` handlers call the store. Applies the per-owner rate limit and chooses `pollIntervalMs`. Replays a claimed call through an in-process server. | Protocol (registration: Hosting) |
| Executor | Data | Runs the tool in-process with its `CancellationToken`. Every write fenced by `instance_id`. Coalesces status messages and retries the final move. | Execution |
| Cancellation registry | Data | The only place that stops local work: `taskId → CancellationTokenSource`. Used by the instance loop, the watchdog and shutdown. Entries removed and disposed on terminal state. | Execution |
| Heartbeat + watchdog | Control | One UPDATE every 5 s extending the lease on the database clock and reporting recent claim count. Zero rows → instance was declared dead: fence. Monotonic timer fences if no heartbeat succeeded for 75 s. Dedicated thread and connection. | ControlPlane |
| Instance loop | Control | Every 500 ms: one query for this instance's rows and pending answers; cancel tokens of tasks that left `active_tasks`; deliver answers when a running slot is free; claim queued work into free slots. Refreshes admission statistics every 5 s. | ControlPlane |
| Leader duties | Control | Only on the active instance with the lowest `instance_id`. Reaper every 5 s: mark expired instances dead, move every claimed task without a live owner, expire tasks past TTL. Cleaner every 60 s: delete finished tasks past deletion time, repeating batches until caught up. | ControlPlane |
| Finished-task cache | Data | In-memory, per instance, bounded. Finished tasks never change, so entries live until `result_expires_at` with no invalidation. Owner check on every hit. | Storage |

## 4.2 Design principles

- **The database clock is the only clock for leases.** Local clocks are used only as monotonic
  timers for self-fencing, never compared across machines.
- **Ending a task is a move.** The row leaves `active_tasks` and enters `finished_tasks` in one
  statement; the first delete wins.
- **Hot data stays small, in rows and in writes.** Time-critical statements read only operational
  tables; each task writes to its hot row a handful of times, not once a second.
- **Accept only what can start in time.** Work is pulled by instances with free slots; admission
  refuses a call whose estimated wait exceeds the limit.
- **Ownership is explicit and happens once.** A running task belongs to one live instance; queued
  tasks belong to nobody; nothing is claimed twice.
- **A reaped instance has already stopped.** The self-fence threshold sits below the lease, so by
  the time any peer can reap an instance it has cancelled its own work.
- **Overload slows requests, never heartbeats.** The control plane has its own threads and
  connections (DD-8).
- **Polling converges.** Every cross-instance effect (cancel, answer, crash) is found by a query on
  database state; there are no messages to lose.
- **Lost work fails clearly.** Infrastructure failures are recorded as such and never retried
  behind the client's back (DD-2).
