# Architecture v1.4 — index

*McpTasks.Durable — Multi-instance architecture v1.4*. These files are the canonical
architecture the project works against.

Read only the file your task needs. Each line says what the file answers.

| File | Answers |
|---|---|
| [01-summary.md](01-summary.md) | The design in brief, issue list F1–F7 / L1–L9 with one-line fixes, what the design depends on. |
| [02-context-and-scope.md](02-context-and-scope.md) | The problem, what is in and out of scope for v1, the "fail fast, never fail from load" principle. |
| [../decisions/README.md](../decisions/README.md) | DD-1 … DD-10: why the design is this small, cost of each choice, when to revisit. |
| [04-overview.md](04-overview.md) | Components per instance, data plane vs control plane, design principles. |
| [05-data-model.md](05-data-model.md) | The four tables, columns, the move statement, read order, indexes, per-provider table tuning. |
| [06-flows/](06-flows/README.md) | Step-by-step flows: admission, creation/polling, instance loop, answers, cancel, heartbeat/reaper, results, shutdown. |
| [07-state-machine.md](07-state-machine.md) | Task states and the race/precedence table. |
| [08-failure-modes.md](08-failure-modes.md) | Each failure mode F1–F7, L1–L9: problem, fix, guarantee. |
| [09-load-and-capacity.md](09-load-and-capacity.md) | Reference scenario, cost per task, envelope, connection budget. |
| [10-timing-and-defaults.md](10-timing-and-defaults.md) | Every timer and limit with its default and the rule linking them; resulting guarantees. |
| [11-packaging-and-deployment.md](11-packaging-and-deployment.md) | Packages, extension points, probes, rollout and scale-in rule, startup guardrails. |
| [12-observability.md](12-observability.md) | Metrics and alerts. |
| [13-test-matrix.md](13-test-matrix.md) | 16 chaos scenarios and 8 load tests with pass criteria. |
| [14-roadmap.md](14-roadmap.md) | v1, v1.x, conditional and deferred work. |
| [15-open-questions.md](15-open-questions.md) | Assumptions still to confirm (SDK hooks, SEP-2663 details, failover times, …). |

There is no section 3 file: the design decisions live in [`../decisions/`](../decisions/README.md),
one file per decision.

## Colour language used in diagrams

Blue: instances and normal operation · green: database and conditional writes · violet: in-process
cancellation registry · teal: background loops · amber: waiting states · red: failures.
