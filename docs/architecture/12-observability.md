# 12 Observability

Metrics are named so that every failure mode and the DD-1 budget show up in monitoring before
users report them. OpenTelemetry metrics and traces.

| Metric | Type · attributes | Why it matters |
|---|---|---|
| `mcptasks.tasks.active` | gauge · instance, state | Running and held-waiting tasks per instance. |
| `mcptasks.queue.depth` / `.oldest_age` | gauge | Main autoscaling input. |
| `mcptasks.queue.wait` | histogram | Time from `tools/call` to claim. |
| `mcptasks.admission.estimated_wait` | gauge | What admission decides from; compare with actual queue wait. |
| `mcptasks.calls.rejected` | counter · reason (`owner_queue_full`, `queue_wait`, `queue_full`, `rate_limited`, `shed`, `fenced`) | Back-pressure at the edge. |
| `mcptasks.tasks.terminal` | counter · status, reason | Separates tool errors from infrastructure failures; measures the DD-1 budget. |
| `mcptasks.instance.restarts` | counter · cause | R in the DD-1 formula; divide by instance count for E. |
| `mcptasks.heartbeat.duration` / `.failures` | histogram / counter | Early warning for F1, F2, L1. |
| `mcptasks.heartbeat.lateness` | histogram | How late the heartbeat thread woke; non-zero means CPU starvation. |
| `mcptasks.fence.events` | counter · reason | Zombie activity (F2, F4); zero outside real partitions. |
| `mcptasks.reaper.instances_reaped` | counter | Near zero outside real crashes. |
| `mcptasks.pool.wait` | histogram · pool (main, control) | Data-plane pressure; drives shedding. |
| `mcptasks.loop.duration` | histogram | Instance-loop cost as task count grows. |
| `mcptasks.answers.waiting_for_slot` | gauge | Answers held back by full instances (L6). |
| `mcptasks.db.cleanup_debt` | gauge · provider | Dead row versions in `active_tasks` (PostgreSQL); version store size (SQL Server) (L4). |
| `mcptasks.db.oldest_xact_age` | gauge | Anything holding back vacuum or version cleanup (L4). |
| `mcptasks.cleaner.backlog` | gauge | Finished rows past `delete_after` (L7). |
| `mcptasks.cache.hits` / `.misses` | counter | Finished-task cache effectiveness. |

All metrics come from one `Meter`, `McpTasks` (enable it with `AddMeter("McpTasks")`, TEL-001). A series is kept
by the instance that counted it. When an instance exits, for example after a drain, its counters leave with it
unless the host pushes metrics (OTLP) and flushes at shutdown: a pull-based scrape cannot read the `drained`
count of an instance that is gone. Crashed work is seen by the survivors (`instance_dead`, `instances_reaped`).

Console logs are not a substitute for these metrics: on Azure Container Apps with Log Analytics, about a
quarter of the console lines can be lost under a burst, and the first ingestion of a new workspace
can lag for a long time. Alert on metrics; use logs for diagnosis only.

## 12.0 Traces

One `ActivitySource`, `McpTasks` (enable it with `AddSource("McpTasks")`), with one span per operation
(TEL-010, TEL-013 to TEL-017). Instances are tied together by the attribute `mcptasks.task.id`, not by a
trace context stored with the task: a trace backend shows one trace per operation on one instance, and
a task is followed across instances by searching for its id.

| Span | Kind | Where |
|---|---|---|
| `mcptasks.call` | server | the accepted `tools/call` (admission and enqueue) |
| `mcptasks.get`, `.update`, `.cancel` | server | the task handlers |
| `mcptasks.claim` | internal | each claim statement |
| `mcptasks.execute` | internal | from the start of the tool to the final move |
| `mcptasks.move` | internal | the final move, a child of `execute` |
| `mcptasks.signal.send`, `.signal.receive` | producer, consumer | broker signals |

Span status is an error only for infrastructure failures, never for tool errors, cancels, refusals or
a missing task (the same meaning as the `terminal` metric). Attributes never carry payloads, arguments,
results, answers, user subject or issuer, or exception text. When nothing listens, no span is created.

## 12.1 Suggested alerts

- DD-1 budget: share of `tasks.terminal` with reason `drained` or `instance_dead` above 0.5 % over
  30 days.
- Any `fence.events` with reason `watchdog`, or `instance_dead` without a matching instance restart.
- `heartbeat.duration` p99 above 1 s for 5 minutes, or `heartbeat.lateness` p99 above 2 s.
- `calls.rejected` with reason `queue_wait` or `shed` above zero for 10 minutes: fleet under-sized.
- `queue.oldest_age` above `AdmissionMaxWait`: admission estimates are wrong.
- `db.cleanup_debt` above 50 000 dead rows (PostgreSQL) or 2 GB of version store (SQL Server), or
  `db.oldest_xact_age` above 5 minutes.
- `cleaner.backlog` growing for an hour.
