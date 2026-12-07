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
| TEL-010 | Span model (which operations get spans, attribute names): not defined. | §12 | **Open** |
| TEL-011 | Every started host with a storage provider MUST read the diagnostics (TEL-007) in the background, once after start and then 30 s after each read ends, never during metric collection and without delaying host start. After a failed read both gauges MUST report nothing until a read succeeds; a failure is logged as a warning and MUST NOT stop the host or the later reads. | §12 | unit |
| TEL-012 | `mcptasks.instance.restarts` `cause` ∈ {`drain`, `fence`}: `drain` for a process that is stopping, `fence` for a new registration in the same process after a fence (when each is counted: CTL-046, CTL-017). Alerts and queries that take R of the DD-1 formula from this counter MUST count `cause` = `drain` only. | §12, DD-1 | unit, review |

## Notes

- Restarts (TEL-012): a crashed process counts no restart (see `mcptasks.reaper.instances_reaped`),
  and a `drain` count arrives only if the host's exporter flushes on shutdown.
- Instance labels (TEL-008) are meter attributes, which not every exporter turns into series
  labels: queries and alerts cannot rely on them.
