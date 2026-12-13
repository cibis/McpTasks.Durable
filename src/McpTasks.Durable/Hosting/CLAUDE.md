# Hosting module (`hosting`)

The package's front door: `WithDurableTasks`, `DurableTasksOptions`, validation and startup
guardrails, health checks, the preStop entry point, extension points (owner resolver, request
protector, terminal callback, labels, the optional signal broker `IMcpTaskSignalBroker`, DD-14).
Owns the **entire public API** of the core package.

## Read for a task
- Spec: `docs/specs/hosting.md` (HST-*).
- Defaults and the rules between timers: `docs/architecture/10-timing-and-defaults.md`.
- Guardrails and probes: `docs/architecture/11-packaging-and-deployment.md` §11.3–11.4.

## Contracts
- **Owns:** `Contracts/` (all public types) and `../PublicAPI.*.txt`. See `Contracts/README.md`.
- **Uses:** Storage `ITaskStorageProvider` (startup checks, schema version); ControlPlane
  `IInstanceState` (health), `IDrainControl` (preStop); Telemetry names.

## Must never break
- Liveness never touches the database (HST-020).
- Invalid timer ratios stop startup (HST-011); `WithTasks` + `WithDurableTasks` stops startup (HST-002).
- No public type outside `Contracts/` (HST-003).

## Layout
`Contracts/` public types · `Registration/` DI wiring · `Options/` validation and binding ·
`Health/` live, ready, startup checks · `PreStop/` entry point.
