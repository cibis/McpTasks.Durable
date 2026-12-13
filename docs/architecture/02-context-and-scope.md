# 2 Context and scope

## 2.1 The problem

MCP Tasks (`io.modelcontextprotocol/tasks`, SEP-2663) let a server answer a slow `tools/call`
with a task handle. The client polls `tasks/get`, answers questions with `tasks/update` and stops
work with `tasks/cancel`. The official C# SDK ships only an in-memory store, so behind a load
balancer a task created on one instance is invisible to the others. A shared database fixes reads
but leaves five problems:

1. An answer received on instance B must wake the tool waiting on instance A.
2. A cancel received on B must stop the work running on A.
3. If A crashes, its tasks stay "working" until TTL and clients keep polling.
4. Work pinned to the receiving instance cannot be rebalanced, and full instances reject calls.
5. Nobody can prove a store follows the spec.

The SDK's task package (`ModelContextProtocol.Extensions.Tasks`) offers `IMcpTaskStore` and
`WithTasks`, but its pipeline runs a tool on the instance that received the call. The library
therefore implements the store **and** adds two `tools/call` filters: one queues the call instead
of running it, one gives the claimed tool a token the library can cancel (DD-9).

## 2.2 In scope

- Durable task state in PostgreSQL or SQL Server, shared by all instances, with owner scoping and TTL.
- An optional signal broker that replaces polling between instances (DD-14).
- Accept now, run when there is capacity: a database queue that instances claim from, with
  admission that refuses work it cannot start in time.
- Crash detection within a bounded time: a lost instance's running tasks fail with a recorded
  reason; queued tasks are claimed elsewhere.
- Cross-instance cancellation that stops running work; answers delivered exactly once.
- Predictable behaviour under sustained load: overload slows or refuses requests and never fails
  running work.
- A conformance suite usable against any `IMcpTaskStore`.

## 2.3 Out of scope for v1

| Item | Decision | Where it goes instead |
|---|---|---|
| Surviving frequent restarts without losing work | DD-1 | Work running past the drain window fails as `drained`. |
| Automatic retry or resume of lost work | DD-2 | Clients resubmit after an infrastructure reason. |
| Signal bus and running-status cache | DD-3 | v1.x, additive, if latency or read load requires it. |
| Durable execution, engine adapters | DD-5 | Only if a DD-5 trigger fires. |
| SQLite, MySQL | DD-6 | Local development uses PostgreSQL or SQL Server in a container. |
| Long-term history and audit tables | DD-7 | Terminal-task callback or an export job over `finished_tasks`. |
| Exactly-once side effects in arbitrary code | — | Tools pass their own idempotency keys. |
| Push notifications across instances | F7 | Polling is the contract. |
| Read replicas, multiple regions | — | Deferred; `active_tasks` is never read from a replica. |

## Principle: fail fast, fail clearly, never fail from load

Every event that removes an instance (crash, deploy, scale-in, node drain, self-fence) fails the
tasks it is running and records why. Queued tasks belong to no instance and are claimed
elsewhere. Load is different: a busy fleet slows down, queues and, at the edge, refuses new calls
with a retryable error. **It must never fail work that is already running.**
