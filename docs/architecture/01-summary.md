# 1 Executive summary

A queue in the database that every instance claims from, a fenced claim, an atomic move to
`finished_tasks`, a heartbeat lease on the database clock and a self-fence watchdog. Every mechanism
answers one question: *does it add a guarantee nothing else already gives?*

## Load handling

- A control plane with its own threads and connections, so overload never looks like death (DD-8).
- Admission by estimated wait, plus a per-owner queue cap.
- Queue-aware `pollInterval` and a per-owner `tasks/get` rate limit.
- Status writes on change, at most every 15 s; table tuning for queue churn.
- Resumed waits take a running slot; the cleaner keeps up; results are retried until the fence
  deadline.

## Shape

One 500 ms **instance loop** polls and claims. The reaper and the cleaner run only on a **leader**
(the active instance with the lowest ID). There are two database providers, no public extension
points, and a matrix of 16 chaos scenarios and 8 load tests.

Deliberately absent: a reaper circuit breaker (self-fencing already guarantees a reaped instance has
stopped its tools), a signal bus and a public task cache (DD-3), a separate orphan sweep (the reaper
is the sweep), history tables beyond the protocol TTL (DD-7), SQLite (DD-6), schema-placement options
and IIS.

## Issues and fixes

| ID | Issue | Severity | Fix |
|---|---|---|---|
| F1 | Database failover makes every instance look dead | High | Lease ≥ failover + 4 heartbeats; renew expired leases; reaper acts only with a fresh own heartbeat and 10 s after its own reconnect. |
| F2 | Fencing protects rows, not the outside world | High | Self-fence watchdog on a monotonic clock, on a dedicated thread; writes fenced by `instance_id`; registry reconciliation on every poll. |
| F3 | Restarts fail tasks that outlast the drain window | Accepted (DD-1) | Drain sequence; budget formula; scale-in only when free or in a quiet window. |
| F4 | A dead instance takes on work | High | Claim under a share lock on its own active row; reaper sweeps every claimed task without a live owner. |
| F5 | An answer is delivered twice | Medium | One conditional delivery claim; the poller reads `input_requests` directly. |
| F6 | Work pinned to the receiving instance | High | Queue and claim with `SKIP LOCKED`; admission by estimated wait. |
| F7 | Notifications cannot cross instances | Medium | Polling is the contract; server-chosen `pollInterval`. |
| L1 | Overload makes heartbeats miss; healthy instances fence | High | Control plane on own thread and connections; statement timeouts; shed requests before heartbeats suffer (DD-8). |
| L2 | Queue accepts work that will expire before it runs | High | Admit only if estimated wait ≤ `AdmissionMaxWait`; per-owner cap. |
| L3 | Clients poll a large backlog at full rate | High | `pollInterval` from estimated wait (5–30 s while queued); per-owner rate limit. |
| L4 | Queue-table churn and bloat slow every claim | High | Few writes per task; per-provider table settings; oldest-transaction alert; 72 h soak. |
| L5 | Autoscaler scale-in kills running and waiting work | Medium | Automatic scale-in only when p95 duration fits the drain window; otherwise only in a quiet window. |
| L6 | Answered waits oversubscribe their instance | Medium | Delivery waits for a free running slot; resumes go before new claims. |
| L7 | Cleanup falls behind arrivals | Medium | Cleaner repeats batches until caught up; partition above 500 000 tasks/day. |
| L8 | Connection counts exceed the server limit | Medium | Connection budget rule; PgBouncer transaction mode for main pool; separate SQL Server control pool. |
| L9 | A finished result is lost when the database is briefly away | Medium | Final move retried until the self-fence deadline. |

## What the design depends on (bottom line)

Five tests carry the design: pause an instance past its lease; restart the database for
30–60 s (both providers); kill an instance that has claimed work while other work is queued;
saturate the database to 95 % CPU for ten minutes; poll a 10 000-task backlog. If **no healthy
instance fences, no task is failed wrongly, and the backlog adds under 500 reads/s**, the rest of
v1 is low-risk engineering.
