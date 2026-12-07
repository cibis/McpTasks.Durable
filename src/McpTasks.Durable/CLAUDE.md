# McpTasks.Durable (core package)

One assembly, six modules as folders. Each module has its own `CLAUDE.md`, spec and `Contracts/`.

| Folder | Module id | One line |
|---|---|---|
| `Hosting/` | hosting | Public API, options, DI registration, guardrails, health checks |
| `Protocol/` | protocol | MCP handlers, admission, pollInterval, rate limit, shedding |
| `Storage/` | storage | Data model, provider/dialect contract, move, read path, cache |
| `Execution/` | execution | Executor, cancellation registry, slots, answers, result retry |
| `ControlPlane/` | control-plane | Heartbeat/watchdog, instance loop, leader reaper/cleaner, drain |
| `Telemetry/` | telemetry | Metric/trace names and recording helpers |

Planes (DD-8): **data plane** = Protocol + Execution on the main connection pool;
**control plane** = ControlPlane on its own threads and connections. Nothing in the data plane may
block the heartbeat.

`PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` belong to hosting. The `.csproj` is repo-level.
