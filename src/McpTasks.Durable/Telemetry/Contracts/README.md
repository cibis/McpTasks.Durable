# Telemetry contracts — names

Owner: `telemetry`. The names are a contract with users and their queries and alerts: renaming is
a breaking change (TEL-002). Other modules record through these helpers and never create their own
instruments.

| Contract | Shape (prose) | Spec |
|---|---|---|
| `McpTasksTelemetry` | Meter and ActivitySource name (`McpTasks`); duration unit `s`; one constant per instrument name from §12; attribute key constants (`instance`, `state`, `status`, `reason`, `cause`, `pool`, `provider`); allowed `state`, `reason`, `pool` and `cause` values (`RestartCauses`: `drain`, `fence`, the strings `InstanceRestarted(cause)` takes). | TEL-001…006, TEL-012 |
| `IMcpTasksMetrics` | Typed recording methods for counters and histograms (e.g. `CallRejected(reason)`, `TaskTerminal(status, reason)`, `HeartbeatCompleted(duration, lateness)`, `FenceEvent(reason)`, `PoolWait(pool, duration)`). `Observe…` methods take the source of each observable gauge; the owner of the numbers (slots, admission statistics, cleaner backlog) supplies it, and it must not block. Telemetry itself supplies the storage diagnostics. | TEL-002…008 |
| `CallRejectionReason`, `FenceReason`, `McpTasksPool` | Enums for the closed attribute value sets. | TEL-003, 005, 006 |
| `ActiveTaskCounts` | Source value of `mcptasks.tasks.active`: instance ID, running, waiting. | TEL-002 |
| `IMcpTasksTracing` | The one `ActivitySource`. Span model open (TEL-010). | TEL-001 |
| `AddMcpTasksTelemetry` | Registers `IMcpTasksMetrics`, `IMcpTasksTracing` and `IMeterFactory` as singletons, and a hosted service that reads the storage diagnostics; safe to call twice. The caller has nothing else to register. The meter is created through that `IMeterFactory`, so `Instrument.Meter.Scope` is the factory of the container: filter on it to tell the instruments of two containers apart. Instance labels come from `IOptions<DurableTasksOptions>`. The hosted service uses `ITaskStorageProvider` and `TimeProvider` if registered; without a provider it does nothing. | HST-001, TEL-001, TEL-007, TEL-008, TEL-011 |

## Instance labels

`DurableTasksOptions.InstanceLabels` are read once and become the tags of the meter
(`Instrument.Meter.Tags`) and of the activity source (`ActivitySource.Tags`). Measurements do not
carry them. Whether a backend shows meter tags depends on the exporter; to filter by them there
regardless, set the same values as OpenTelemetry resource attributes in the host.
