# Design decisions

Each decision is deliberate, states its cost and names the measurement that would make us revisit
it. None closes a door: everything deferred can be added later as new columns, a new table or a new
registration, without changing the queue, the claim, the move or the lease model.

| ID | Decision |
|---|---|
| [DD-1](DD-1-rare-restarts.md) | Not engineered for numerous deployments per day |
| [DD-2](DD-2-lost-work-fails.md) | Lost work fails; no automatic retry or resume |
| [DD-3](DD-3-no-extension-points.md) | No extension points in v1 (no public cache; signal broker added by DD-14) |
| [DD-4](DD-4-one-role.md) | One role, one Deployment |
| [DD-5](DD-5-in-process-execution.md) | In-process execution only |
| [DD-6](DD-6-two-providers.md) | Two providers, PostgreSQL and SQL Server; no SQLite |
| [DD-7](DD-7-finished-until-ttl.md) | Finished tasks kept until their TTL; no history tables |
| [DD-8](DD-8-overload-not-death.md) | Overload must never look like death |
| [DD-9](DD-9-sdk-task-store.md) | Build on the SDK's `WithTasks` with our own `IMcpTaskStore`; replay claimed calls |
| [DD-10](DD-10-migrate-command.md) | Schema is applied by a `migrate` command of the server |
| [DD-11](DD-11-no-kubernetes.md) | No Kubernetes support and no shipped dashboards |
| [DD-12](DD-12-optional-request-protection-and-owner-options.md) | Request protection is optional; owner options (default, by claim, shared) |
| [DD-14](DD-14-signal-broker.md) | Optional signal broker replaces polling between instances |
| [DD-15](DD-15-idle-load.md) | Idle load: scheduled leader, statistics on demand, polling back-off |

New decisions: add `DD-<next number>-<slug>.md` with the same headings (Decision, Why, Cost/Consequences,
Revisit when) and a row here. Decisions are repo-level files (unscoped session).
