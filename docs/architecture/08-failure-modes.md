# 8 Failure-mode analysis

F1–F7 are multi-instance failure modes. L1–L9 appear under sustained load.

## F1 · Database failover marks every instance dead — High
**Problem.** During a failover no instance can heartbeat. If leases expire first, the first reaper
back fails everyone's tasks and the peers then fence.
**Fix.** (1) Lease ≥ measured failover + 4 heartbeats (default 90 s for failovers under 70 s).
(2) The heartbeat renews an expired lease as long as the row is not dead. (3) The reaper acts only
if its own heartbeat succeeded within 10 s and its connection has been back for 10 s. No circuit
breaker is needed (§6.6).
**Guarantee.** An outage shorter than the self-fence threshold minus one heartbeat (~70 s) fails no
task. (The bound comes from the watchdog, which fences at 75 s, before the lease runs out.)

## F2 · Fencing protects rows, not the outside world — High
**Problem.** A paused or partitioned instance keeps running tools that send emails or charge cards
after its tasks were failed, so a resubmitted call runs the side effect twice.
**Fix.** The watchdog cancels every token 75 s after the start of the last successful heartbeat,
before any peer can reap (lease 90 s). It runs on a dedicated thread, so thread-pool starvation cannot
delay it. Writes are fenced by `instance_id`. The instance loop reconciles the registry every tick,
closing the gap for a paused instance within 0.5 s of resuming. Tools calling payment or messaging
APIs pass their own idempotency keys.
**Test.** `docker compose pause` past the lease; assert no writes and no tool activity after the
fence time.

## F3 · Restarts fail running tasks that outlast the drain window — Accepted (DD-1)
Mitigations: drain sequence (§6.8); grace period near p95 task duration; `maxSurge: 1`,
`maxUnavailable: 0`; scale-in rule (§11.3); `MaxInputWait`; a liveness probe that never touches the
database; the corrected budget metric with its alert.

## F4 · A dead instance takes on work — High
**Problem.** An instance paused past its lease could claim work after it was reaped and its row
deleted; no reaper would ever select those tasks.
**Fix (two layers).** (1) The claim locks the instance's own row in share mode and requires
`state = 'active'`; the reaper's update waits for the claim to commit and then sees the claimed
tasks; a dead instance claims nothing and fences. (2) The reaper's sweep moves every claimed task
whose owner has no active row, dead or missing, so bugs and manual edits cannot leave a task
"working" forever.

## F5 · An answer is delivered twice — Medium
**Fix.** Every path delivers through the same conditional claim on `delivered_at`. The instance loop
reads pending answers straight from `input_requests`.

## F6 · Work pinned to the receiving instance — High
**Fix.** Queue and claim with `SKIP LOCKED`; held waits count separately; admission by estimated wait
(L2); autoscale out on queue depth and oldest queued age.

## F7 · Notifications cannot cross instances — Medium
**Fix.** Polling is the contract (README); notifications are best effort. The server chooses
`pollInterval` (§6.2).

## L1 · Overload makes heartbeats miss; healthy instances fence — High
**Problem.** A saturated database, exhausted pool or starved thread pool delays heartbeats. After
75 s the instance fences and fails all its running work; under uniform overload many do so at once
and clients resubmit.
**Fix.** DD-8: dedicated heartbeat thread and connection; control statement timeout 2 s, data 5 s;
the data plane refuses calls with a retryable error (`retryAfterSeconds`) when its pool wait passes
2 s; clients back off with jitter. Load test L2 requires zero fences.

## L2 · The queue accepts work that will expire — High
**Problem.** A fixed queue limit ignores drain speed; accepted work fails as `ttl` hours later.
**Fix.** Admission by estimated wait, per-owner cap, hard cap as safety net (§6.1).

## L3 · Clients poll a large backlog at full rate — High
**Problem.** 10 000 queued tasks polled every second add 10 000 reads/s when the fleet is busiest.
**Fix.** Queue-aware `pollInterval` (5–30 s while queued) and the per-owner rate limit (§6.2).

## L4 · Queue-table churn and bloat — High
**Problem.** Insert/update/delete per task, and frequent status writes would add more; dead
versions at the queue head slow every claim; a long transaction anywhere stops vacuum.
**Fix.** Few writes per task (no signal flag; status on change, ≤ every 15 s). PostgreSQL:
fillfactor and autovacuum settings. SQL Server: RCSI, sequential clustered key,
`OPTIMIZE_FOR_SEQUENTIAL_KEY`, batches under the escalation threshold (§5.5). Alerts on cleanup debt
and oldest transaction age; test L4 runs 72 h on each provider.

## L5 · Autoscaler scale-in kills running and waiting work — Medium
**Problem.** Scale-in is a restart for the instance it removes; with daily cycles it happens daily. Held
waits can last 60 min against a 5-min grace period.
**Fix.** Scale-in rule (§11.3): automatic only when p95 duration including waits fits the drain
window; otherwise only in a quiet window, one instance at a time.

## L6 · Answered waits oversubscribe their instance — Medium
**Fix.** Delivery waits for a free running slot; answered tasks go before new claims (§6.4).

## L7 · Cleanup falls behind arrivals — Medium
**Problem.** A cleaner that deletes one batch a minute falls behind as soon as more tasks than one
batch end each minute.
**Fix.** The leader's cleaner repeats batches of 1 000 until nothing is due or 30 s pass, every 60 s
(~60 000 rows/min). Above 500 000 tasks/day partition `finished_tasks` by day on `delete_after` and
drop partitions (script in v1.x; manual until then). Results capped at 1 MiB.

## L8 · Connection counts exceed the server limit — Medium
**Fix.** Connection budget (§9.4). PostgreSQL: no advisory locks, no LISTEN/NOTIFY, no session state
on the main pool, so it can sit behind PgBouncer in transaction mode; the three control connections
go direct. SQL Server: control connections use a separate connection string (own
`Application Name`), so SqlClient keeps them in a separate pool that request traffic cannot exhaust.

## L9 · A finished result is lost during a short outage — Medium
**Fix.** The final move is retried from memory until the self-fence deadline, and no longer than
the self-fence time after the first failure (§6.7).
