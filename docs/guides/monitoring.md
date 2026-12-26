# Monitoring

What to export from a server that uses McpTasks.Durable, and what to alert on. The library records
OpenTelemetry metrics and traces; it exports nothing itself. Your host adds the exporter. Names and
meaning: `docs/architecture/12-observability.md` (§12, §12.1) and `src/McpTasks.Durable/Telemetry/Contracts/README.md`.

Alert on metrics. Console logs are for diagnosis only: under a burst a share of the lines can be lost
(for example on Azure Container Apps with Log Analytics).

## What to export

- Meter: `McpTasks`. Activity source: `McpTasks`. Duration instruments use the unit `s`.
- In your host, add both to OpenTelemetry (`AddMeter("McpTasks")`, `AddSource("McpTasks")`), then an exporter.
- Set `service.instance.id` (the instance name) as a resource attribute. The library's instance labels
  (`DurableTasksOptions.InstanceLabels`) are tags of the meter, which not every exporter turns into
  series labels: do not rely on them in queries.
- Each instance exports its own numbers. Sum counters across instances; take the maximum or the
  per-instance value of gauges, as the table below says.

The sample server (`samples/McpTasks.Sample.Server`) does exactly this, off by default, switched on by
two settings (REF-041):

| Setting | Effect |
|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Non-blank: exports metrics and traces over OTLP. The standard `OTEL_EXPORTER_OTLP_PROTOCOL`, `_HEADERS` and so on apply. |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | Non-blank: exports metrics and traces to Azure Monitor (Application Insights). |

Set either, both or neither. With neither, OpenTelemetry is not registered at all. Copy the block
"optional export of metrics and traces" from the sample's `Program.cs` into your own host; the packages are
`OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol` and
`Azure.Monitor.OpenTelemetry.Exporter`, and none of them is a dependency of the library packages.

## Three setups

### 1. OTLP collector

Run an OpenTelemetry Collector next to the servers and point them at it:

```bash
export OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317     # gRPC (default protocol)
dotnet run                                                         # or the container
```

The collector then forwards to any backend (Grafana, Datadog, Azure Monitor, ...). Use
`OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` with the endpoint `http://otel-collector:4318` for HTTP.

### 2. Azure Monitor / Application Insights

```bash
export APPLICATIONINSIGHTS_CONNECTION_STRING="InstrumentationKey=...;IngestionEndpoint=https://..."
```

Put the connection string in the platform's secret store (on Azure Container Apps, a secret referenced
by the environment variable), not in a file in the repository. Metrics appear as custom metrics
(Log Analytics `AppMetrics` / metrics explorer, namespace `azure.applicationinsights`); the spans appear
as requests and dependencies. Write the alerts below as metric alert rules or log queries.

### 3. Prometheus (through a collector)

Servers send OTLP to a collector (setup 1); the collector exposes them with its `prometheus` exporter
(or remote-writes them) and Prometheus scrapes the collector. Metric names turn dots into underscores
and durations (unit `s`) get the suffix `_seconds`: `mcptasks.heartbeat.duration` becomes
`mcptasks_heartbeat_duration_seconds_bucket`, counters get `_total`.

```yaml
# collector: receivers [otlp] -> exporters [prometheus] (endpoint 0.0.0.0:8889)
```

## The metrics, by what they tell you

| Question | Metrics (attributes) |
|---|---|
| Is work waiting, and for how long? | `mcptasks.queue.depth`, `mcptasks.queue.oldest_age` (gauges; the main autoscaling input); `mcptasks.queue.wait` (histogram, `tools/call` to claim); `mcptasks.admission.estimated_wait` (gauge: what admission decides from; compare with the actual wait) |
| Is the fleet sized right? | `mcptasks.tasks.active` (`instance`, `state` = `running` / `waiting`); `mcptasks.calls.rejected` (`reason`: `owner_queue_full`, `queue_wait`, `queue_full`, `rate_limited`, `shed`, `fenced`); `mcptasks.answers.waiting_for_slot` (answers held back by full instances) |
| Do tasks end as they should? | `mcptasks.tasks.terminal` (`status`, `reason`): separates tool errors from infrastructure failures; the DD-1 budget is measured here. `mcptasks.instance.restarts` (`cause`: `drain`, `fence`) |
| Are instances healthy? | `mcptasks.heartbeat.duration`, `mcptasks.heartbeat.lateness` (histograms; lateness above zero means CPU starvation), `mcptasks.heartbeat.failures`; `mcptasks.fence.events` (`reason`: `watchdog`, `reaped`; zero outside real partitions); `mcptasks.reaper.instances_reaped` (near zero outside real crashes) |
| Is the database under pressure? | `mcptasks.pool.wait` (`pool`: `main`, `control`; drives shedding); `mcptasks.loop.duration` (instance-loop cost as tasks grow); `mcptasks.db.cleanup_debt` (`provider`: dead row versions on PostgreSQL, version store size on SQL Server); `mcptasks.db.oldest_xact_age` (anything holding back vacuum or version cleanup); `mcptasks.cleaner.backlog` (finished rows past their deletion time) |
| Is the read cache useful? | `mcptasks.cache.hits`, `mcptasks.cache.misses` |

Spans (`mcptasks.call`, `.get`, `.update`, `.cancel`, `.claim`, `.execute`, `.move`, `.signal.send`,
`.signal.receive`) are tied across instances only by the attribute `mcptasks.task.id`. They carry no
payloads, subject or issuer.

## Suggested alerts

Thresholds are the starting points of §12.1; tune them to your load.

| Condition | Threshold | Why | What to do |
|---|---|---|---|
| Share of `tasks.terminal` with reason `drained` or `instance_dead` | above 0.5 % over 30 days | DD-1 budget: restarts and crashes cost running tasks | Find what restarts instances (deployments, scale-in, OOM); raise the grace period; see `docs/decisions/DD-1-rare-restarts.md` |
| `fence.events` with reason `watchdog` | any | An instance lost the database for `SelfFenceAfter` | Check database reachability and CPU starvation of that instance |
| `tasks.terminal` reason `instance_dead` with no matching drain restart (`instance.restarts` cause `drain`) | any | An instance crashed or was killed without draining | Check the platform's events and memory limits; see `reaper.instances_reaped` |
| `heartbeat.duration` p99 | above 1 s for 5 minutes | Early warning of a slow database or network | Check database latency and connection limits |
| `heartbeat.lateness` p99 | above 2 s | The heartbeat thread woke late: CPU starvation | Give the instances more CPU or fewer concurrent tasks |
| `calls.rejected` with reason `queue_wait` or `shed` | above zero for 10 minutes | The fleet is under-sized | Add instances or raise `MaxConcurrentTasks`; check the database |
| `queue.oldest_age` | above `AdmissionMaxWait` | Admission estimates are wrong | Compare `admission.estimated_wait` with `queue.wait`; check for stuck instances |
| `db.cleanup_debt` | above 50 000 dead rows (PostgreSQL) or 2 GB version store (SQL Server) | Cleanup is falling behind | Find long transactions; see `docs/guides/postgresql.md` / `sqlserver.md` |
| `db.oldest_xact_age` | above 5 minutes | Something holds back vacuum or version cleanup | Find and end the transaction |
| `cleaner.backlog` | growing for an hour | Finished rows are not deleted | Check that a leader runs the cleaner and database load |

Notes for writing the rules:

- `instance.restarts` counts `drain` and `fence` only. A crashed process counts nothing (use
  `reaper.instances_reaped` and the `instance_dead` terminal reason), and a `drain` count arrives only if
  your exporter flushes when the process stops. For R of the DD-1 formula count `cause` = `drain`.
- Gauges report only while they have a value; a failed storage read leaves `db.*` without a value until
  the next successful read (every 30 s). Treat a missing series as unknown, not as zero.

## Broker mode

When the Azure Service Bus broker is registered (`docs/guides/signal-broker.md`) these change meaning:

- Admission statistics (the source of `queue.depth`, `queue.oldest_age` and `admission.estimated_wait`)
  are refreshed on demand, not on a fixed poll, so they can be older than in polling mode. An idle
  fleet may show stale values until the next call or signal.
- `queue.depth` is updated only when it is read: its freshness is the freshness of the last refresh, not
  of the moment you scrape it.
- Signal failures (a send or receive that fails) are logged, not metered. Watch the logs of the
  broker (the spans `mcptasks.signal.send` and `.signal.receive` with outcome `error` show them in
  traces) and the Service Bus metrics of the namespace (dead-lettered messages, active messages on
  `work` and `signals`). What happens during an outage is in `docs/guides/signal-broker.md`
  ("When Service Bus is unreachable"): an instance that cannot reach the broker reports not ready.
- Use `queue.depth` and `queue.oldest_age` as the autoscaling input, not the Service Bus queue length:
  the wake-up limit keeps that short.
- `queue.wait` is the figure to trust for the effect of a broker outage on how long callers wait.

## The busy marker of the sample server

When the sample's optional busy marker is on (`Sample:BusyMarker:StorageAccount`, REF-046 to REF-051)
its log lines are the only thing to watch: events 11 (started, Information), 12 (a send failed,
Warning) and 14 (a clear failed, Warning); events 13 and 15 (a successful send or clear, once per
cycle) are Debug. A failure is logged with the exception type only and the loop goes on; repeated
warnings mean the replica may be scaled in while busy or kept up while idle. No metric is added.
