# Telemetry contracts — names

Owner: `telemetry`. The names are a contract with users and their queries and alerts: renaming is
a breaking change (TEL-002). Other modules record through these helpers and never create their own
instruments.

| Contract | Shape (prose) | Spec |
|---|---|---|
| `McpTasksTelemetry` | Meter and ActivitySource name (`McpTasks`); duration unit `s`; one constant per instrument name from §12; attribute key constants (`instance`, `state`, `status`, `reason`, `cause`, `pool`, `provider`); allowed `state`, `reason` (`RejectionReasons`, `FenceReasons`), `pool` and `cause` values (`RestartCauses`: `drain`, `fence`, the strings `InstanceRestarted(cause)` takes). | TEL-001…006, TEL-012 |
| `IMcpTasksMetrics` | Typed recording methods for counters and histograms (e.g. `CallRejected(reason)`, `TaskTerminal(status, reason)`, `HeartbeatCompleted(duration, lateness)`, `FenceEvent(reason)`, `PoolWait(pool, duration)`). `Observe…` methods take the source of each observable gauge; the owner of the numbers (slots, admission statistics, cleaner backlog) supplies it, and it must not block. Telemetry itself supplies the storage diagnostics. | TEL-002…008 |
| `CallRejectionReason`, `FenceReason`, `McpTasksPool` | Enums for the closed attribute value sets. | TEL-003, 005, 006 |
| `ActiveTaskCounts` | Source value of `mcptasks.tasks.active`: instance ID, running, waiting. | TEL-002 |
| `IMcpTasksTracing` | The one `ActivitySource` and the span helpers (below). Every `Start…` returns `Activity?` (`null` when nobody listens); every `Set…` accepts `null`. Callers write `using var a = tracing.StartX(...)` and never test for null. | TEL-001, TEL-010, TEL-013…017 |
| `McpTasksTelemetry.Spans`, `.SpanAttributes`, `.Outcomes` | Span names (`mcptasks.call`, `.get`, `.update`, `.cancel`, `.claim`, `.execute`, `.move`, `.signal.send`, `.signal.receive`), attribute keys (`mcptasks.task.id`, `.tool.name`, `.task.status`, `.task.reason`, `.instance.id`, `.outcome`) and outcome values (`ok`, `rejected`, `not_found`, `no_effect`, `error`). | TEL-013…016 |
| `AddMcpTasksTelemetry` | Registers `IMcpTasksMetrics`, `IMcpTasksTracing` and `IMeterFactory` as singletons, and a hosted service that reads the storage diagnostics; safe to call twice. The caller has nothing else to register. The meter is created through that `IMeterFactory`, so `Instrument.Meter.Scope` is the factory of the container: filter on it to tell the instruments of two containers apart. Instance labels come from `IOptions<DurableTasksOptions>`. The hosted service uses `ITaskStorageProvider` and `TimeProvider` if registered; without a provider it does nothing. | HST-001, TEL-001, TEL-007, TEL-008, TEL-011 |

## Span helpers (`IMcpTasksTracing`)

```
Activity? StartCall(string toolName)                     // Server; then SetTaskId once enqueued
Activity? StartGet(string taskId) / StartUpdate(...) / StartCancel(...)   // Server
Activity? StartClaim(string instanceId)                  // Internal, new root
Activity? StartExecution(string taskId, string toolName, string instanceId)  // Internal, new root
Activity? StartFinalMove(string taskId, string instanceId)  // Internal, child of ambient (call inside the execution)
Activity? StartSignalSend(string? taskId)                // Producer
Activity? StartSignalReceive(string instanceId)          // Consumer, new root; then SetTaskId once known
void SetTaskId(Activity? a, string taskId)
void SetOutcome(Activity? a, string outcome, string? reason = null)   // outcome: McpTasksTelemetry.Outcomes.*
void SetTerminal(Activity? a, string status, string reason)           // same values as TaskTerminal (TEL-004); outcome ok
void SetInfrastructureFailure(Activity? a)               // outcome error + status Error; never pass exception text
```

Rules for callers (TEL-016, TEL-017): set `error` only when a database or broker call failed; a tool
error, a cancel, a rejection (`SetOutcome(a, Rejected, <RejectionReasons value>)`), a missing task or a
lost move is not an error. Pass nothing beyond these arguments: no payloads, subject, issuer or
exception text. Spans of different instances are tied by `mcptasks.task.id` only; nothing is stored.

## Instance labels

`DurableTasksOptions.InstanceLabels` are read once and become the tags of the meter
(`Instrument.Meter.Tags`) and of the activity source (`ActivitySource.Tags`). Measurements do not
carry them. Whether a backend shows meter tags depends on the exporter; to filter by them there
regardless, set the same values as OpenTelemetry resource attributes in the host.
