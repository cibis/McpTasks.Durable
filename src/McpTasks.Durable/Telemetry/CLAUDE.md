# Telemetry module (`telemetry`)

Metric and trace names and the recording helpers used by every other module.

## Read for a task
- Spec: `docs/specs/telemetry.md` (TEL-*).
- Metrics and alerts: `docs/architecture/12-observability.md`.
- The DD-1 budget the alerts measure: `docs/decisions/DD-1-rare-restarts.md`.

## Contracts
- **Owns:** `Contracts/` — names (`McpTasksTelemetry`) and recording API (`IMcpTasksMetrics`).
- **Uses:** Storage provider diagnostics (cleanup debt, oldest transaction; read here, TEL-011);
  Hosting `DurableTasksOptions.InstanceLabels`. The owners of the other observable gauges supply
  their sources through `IMcpTasksMetrics`.

## Must never break
- Instrument names, types and attributes exactly as §12 (TEL-002). A rename is a breaking change.

## Layout
`Contracts/` · `Metrics/` · `Tracing/`.
