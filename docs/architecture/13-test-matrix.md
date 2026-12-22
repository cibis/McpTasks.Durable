# 13 Test, chaos and load matrix

16 chaos scenarios and 8 load tests, **each run on PostgreSQL and on SQL Server**, in Compose locally
and in kind in GitHub Actions. Load tests run nightly on a dedicated database sized like production.
A nightly load run is not set up: the scenarios run in Compose and, for the two Azure ones, against Azure
Container Apps (§13.3). Every run is started by hand.
Test IDs below (`CH-nn`, `LT-Ln`) are the trait values used in `tests/McpTasks.SystemTests`.

## 13.1 Correctness and chaos

| ID | Scenario | How | Pass criteria |
|---|---|---|---|
| CH-01 | Cross-instance cancel | Start on app1, cancel via app2 | app1's token fires within 0.5 s + jitter + 1 s; late result ignored. |
| CH-02 | Cross-instance answer | Answer via app2, and via app1 (owner) | Tool receives the answer exactly once in both cases. |
| CH-03 | Crash | `docker compose kill app1` with work running and queued | app1's running tasks failed (`instance_dead`) within lease + tick; queued tasks completed by app2. |
| CH-04 | Pause past lease | `docker compose pause app1` for lease + 30 s | No writes or tool activity from app1 after its self-fence (the moment it actually fences, not the deadline that passed while it was paused); new instance ID. |
| CH-05 | Claim races reaper | Test hook pauses app1 between instance lock and claim while app2 reaps | No claimed task left without a live owner after one sweep. |
| CH-06 | Short database outage | Restart the database for 30–60 s (SQL Server: also an AG failover where available) | Zero tasks failed. |
| CH-07 | Long database outage | Stop the database longer than the lease | All instances self-fence; tasks end as `fenced`; no reaping inside the grace period. |
| CH-08 | Partition from database only | Toxiproxy between app1 and the database | app1 self-fences before app2 reaps it. |
| CH-09 | Rolling restart | Replace every instance, one at a time, under load | Tasks shorter than the drain window: no failures. Longer: `drained`. Queued: none lost. |
| CH-10 | Scale-in | Scale 3 → 2 under load | With short tasks: no failures. Only the removed instance's long tasks affected. |
| CH-11 | Admission | Exceed the per-owner cap, the estimated wait and the hard cap in turn | Retryable error with the right reason and `retryAfterSeconds`; no task row created. |
| CH-12 | Operational stays lean | Run 100 000 short tasks | Active rows = queued + running; finished tasks readable until TTL (a `ttl`-failed task for one more TTL), then not found and deleted. |
| CH-13 | Read during move | Hammer `tasks/get` while tasks end | Never a false "not found" inside the TTL. |
| CH-14 | Load follows capacity | Overload 3 instances, then add a 4th | The new instance claims from the backlog within one second. |
| CH-15 | No double claim | Many instances claiming one queue (6 instances; a target may use fewer to fit the database tier of its environment, for example 3 on an Azure SQL S1) | Every task claimed by exactly one instance. Evidence: on Compose the server log of tool runs and the stored instance of each finished task; on Azure the task database only (one finished row and one stored instance per task), and the report names as `not checked on Azure` that no tool ran more than once and that the stored instance is the one that ran the tool. |
| CH-16 | Result during blip | Drop the database for 20 s as tools finish | Results committed after reconnection; none lost; none duplicated. |

## 13.2 Load tests

| ID | Scenario | How | Pass criteria |
|---|---|---|---|
| LT-L1 | Envelope | Ramp to 5 000 running tasks and 50 new tasks/s on 20 instances | Claim and read p99 < 20 ms; statement mix within 20 % of §9.1; database CPU recorded. |
| LT-L2 | Database saturation | Hold the database at 95 % CPU for 10 min with a competing workload | Zero fences; no heartbeat fails and every heartbeat finishes within 5 s, with at most max(3, 2 %) of the heartbeats of an instance over 1 s; excess calls refused with `shed` (some are shed; other admission refusals are allowed; other failures only as connection-level or `-32603` outcomes, at most max(2, 0.01 % of the calls)); no running task failed. |
| LT-L3 | Backlog polling | At least 10 000 queued tasks throughout the window (the backlog is seeded with a margin for the tasks that start running), clients following `pollInterval`, plus one client polling at 50/s | Queued-task reads < 500/s (the mean over the measured window; the highest 10-s mean and the per-second maximum are reported but do not decide), judged once clients that started together have drifted apart (from 120 s after a burst; PRO-017); the aggressive client rate-limited. The queued-task precondition is checked at the start and at the end of the measured window; the backlog is seeded high enough for the drain (18 000 with `MaxQueuedTasks` 20 000). The rate limit is per owner per instance (PRO-011): on a target where one address reaches several instances (a load balancer or ingress) the accepted polls are bounded by instances x the single-instance allowance. |
| LT-L4 | Soak | 72 h at 60 % of the envelope, with a 30-min open transaction every 12 h | Claim p99 flat within 2× start to end; cleanup debt recovers after each transaction; alerts fire during it; SQL Server: no lock escalation events. |
| LT-L5 | Answer burst | 200 waiting tasks per instance, all answered within 10 s | Running tasks never exceed `MaxConcurrentTasks`; every answer delivered once. |
| LT-L6 | Admission accuracy | Bursty arrivals at 2× drain rate for an hour | No `ttl` failures for admitted tasks; actual wait within 2× of the estimate. |
| LT-L7 | Cleaner catch-up | Load 2 million due finished rows, then run normally | Backlog cleared within an hour without raising claim p99. |
| LT-L8 | Connection budget | 20 instances; PostgreSQL main pool behind PgBouncer (transaction mode); SQL Server main pool saturated on purpose | No connection errors; control connections unaffected by pool saturation on either provider. |

## 13.3 Azure target (SQL Server only)

The system tests can run against the sample server on Azure Container Apps with an Azure SQL database
(`deploy/azure/SETUP.md`; PostgreSQL is not in Azure). Only LT-L3 and CH-15 run there; the other 13 of the
16 cases skip with a named gap (no way to kill, pause or cut one replica, no database outage or CPU-limit
driver). Limits of that target, and how the rows account for them:

- An S1 database allows 90 concurrent requests, so CH-15 uses 3 instances and 500 tasks and LT-L3 uses fewer
  callers (limits in the harness, no tier raised).
- Every replica sits behind one ingress address, so the per-instance rate limit bounds the aggressive client
  at instances x the single-instance allowance (LT-L3 row).
- The task database is the only evidence on this target; no check, precondition or wait reads Azure logs. CH-15 is
  judged from the finished rows; CH-03, CH-04 and CH-06 judge from server log lines and name that among their skip
  reasons.
- Azure delivers the stop signal late after a revision restart (see §10, "Observed on Azure Container Apps").

## Reduced set

Tests CH-03, CH-04, CH-06, CH-15 and reduced LT-L2, LT-L3 are the scenarios that exist.
