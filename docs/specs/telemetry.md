# Telemetry — spec (TEL)

Metric and trace names (a contract with users and their queries and alerts) and the recording
helpers. Code: `src/McpTasks.Durable/Telemetry/`.
Contracts: `Telemetry/Contracts/README.md`.

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| TEL-001 | All instruments MUST be created from one `Meter` and traces from one `ActivitySource`, both named `McpTasks`. The `Meter` MUST be created through the `IMeterFactory` of the application's container: its `Scope` is that factory, so every container has instruments of its own. | §12 | unit |
| TEL-002 | The instruments in §12 MUST exist with exactly the listed names, types and attributes. Renaming one is a breaking change. Duration instruments use unit `s`; `state` ∈ {`running`, `waiting`}. | §12 | unit |
| TEL-003 | `mcptasks.calls.rejected` `reason` ∈ {`owner_queue_full`, `queue_wait`, `queue_full`, `rate_limited`, `shed`, `fenced`}. | §12 | unit |
| TEL-004 | `mcptasks.tasks.terminal` MUST carry `status` and `reason` (the `terminal_reason`, or `completed` / `cancelled`). | §12 | unit |
| TEL-005 | `mcptasks.fence.events` `reason` MUST distinguish at least `watchdog` (no heartbeat for `SelfFenceAfter`) from `reaped` (heartbeat updated zero rows). | §12.1 | unit |
| TEL-006 | `mcptasks.pool.wait` MUST carry `pool` ∈ {`main`, `control`}. | §12 | unit |
| TEL-007 | `mcptasks.db.cleanup_debt` and `mcptasks.db.oldest_xact_age` MUST be read through the provider diagnostics contract (Storage) and carry `provider`. | §12 | provider |
| TEL-008 | Instance labels (HST-032) MUST be attached as attributes of the `Meter` and of the `ActivitySource`, under the configured keys and values. They MUST NOT be added to the attributes of measurements (TEL-002). | §11.2 | unit |
| TEL-009 | Removed. | — | — |
| TEL-010 | The span model is exactly the spans of TEL-013…TEL-015, one per operation, all from the `ActivitySource` of TEL-001. No other operation gets a span. Spans of different instances are tied together only by the attribute `mcptasks.task.id`: no trace context is stored or sent through the database or the broker, and no schema column exists for it. | §12 | unit |
| TEL-011 | Every started host with a storage provider MUST read the diagnostics (TEL-007) in the background, once after start and then 30 s after each read ends, never during metric collection and without delaying host start. After a failed read both gauges MUST report nothing until a read succeeds; a failure is logged as a warning and MUST NOT stop the host or the later reads. | §12 | unit |
| TEL-012 | `mcptasks.instance.restarts` `cause` ∈ {`drain`, `fence`}: `drain` for a process that is stopping, `fence` for a new registration in the same process after a fence (when each is counted: CTL-046, CTL-017). Alerts and queries that take R of the DD-1 formula from this counter MUST count `cause` = `drain` only. | §12, DD-1 | unit, review |
| TEL-013 | Request and claim spans (name · kind · attributes): `mcptasks.call` (accepted `tools/call`: admission and enqueue) · Server · `mcptasks.tool.name`, `mcptasks.task.id` (once enqueued), `mcptasks.outcome`, and for `rejected` the `mcptasks.task.reason`; `mcptasks.get`, `mcptasks.update`, `mcptasks.cancel` · Server · `mcptasks.task.id`, `mcptasks.outcome`; `mcptasks.claim` (one claim statement) · Internal, new root · `mcptasks.instance.id`, `mcptasks.outcome`. Broker mode has no further poll span: the poll after a wake-up (CTL-053) is a `mcptasks.claim`, and the check of CTL-071 gets none. | §12, CTL-052 | unit |
| TEL-014 | Execution spans: `mcptasks.execute` (from the start of the tool to the final move) · Internal, new root · `mcptasks.task.id`, `mcptasks.tool.name`, `mcptasks.instance.id`, and at the end `mcptasks.task.status` and `mcptasks.task.reason` with the same values as TEL-004, `mcptasks.outcome`; `mcptasks.move` (the final move) · Internal, child of the ambient activity (the execution) · `mcptasks.task.id`, `mcptasks.instance.id`, `mcptasks.outcome` (`ok`; `no_effect` when the move changed nothing because ownership or state had changed; `error` when it failed). | §12, §7 | unit |
| TEL-015 | Broker spans: `mcptasks.signal.send` · Producer · `mcptasks.task.id` (absent for a wake-up that names no task), `mcptasks.outcome`; `mcptasks.signal.receive` (receive and handling of one signal) · Consumer, new root · `mcptasks.instance.id`, `mcptasks.task.id` once known, `mcptasks.outcome`. | DD-14 | unit |
| TEL-016 | Span status: unset by default and for every outcome except `error`. Only an infrastructure failure (database or broker call failed) sets status Error, together with outcome `error`; a tool error, a cancel, a rejection, a missing task or a lost move never does (matches `terminal` of TEL-004: those are task results). The status carries no description. | §12 | unit |
| TEL-017 | Spans MUST NOT carry payloads, tool arguments, results, answers, user subject or issuer, exception messages or stack traces, or any attribute not named in TEL-013…TEL-015 (instance labels excepted, TEL-008). The helpers MUST cost no more than a failed `HasListeners` check when nobody listens to the source: they return `null`, set nothing and allocate nothing, and every helper accepts the `null` activity. | §12 | unit |

## Notes

- A "new root" span (TEL-013…TEL-015) never has a parent, even when an ambient activity exists. Task and instance IDs in span attributes use the hyphenated GUID form (`D`), as in the rest of the protocol.

- Span attribute keys are distinct from the metric attributes (`status`, `reason`, `instance`): spans use the prefixed keys of TEL-013…TEL-015.

- Restarts (TEL-012): a crashed process counts no restart (see `mcptasks.reaper.instances_reaped`),
  and a `drain` count arrives only if the host's exporter flushes on shutdown.
- Instance labels (TEL-008) are meter attributes, which not every exporter turns into series
  labels: queries and alerts cannot rely on them.
