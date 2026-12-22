# User guides

Owned by the `reference` module. Each guide is task-oriented and links back to specs rather than
restating them. Guides without a link (`client-contract.md`, `operations.md`, `hosts.md`) are planned and do not exist yet.

| Guide | Content | Source |
|---|---|---|
| [`getting-started.md`](getting-started.md) | Install, a tool, registration, migrate and run, calling it, failures, the steps before real users | REF-037 |
| [`input-requests.md`](input-requests.md) | A tool that asks the user a question (one complete `ElicitAsync` example, accept and decline), capability checks, answering input requests as a client | PRO-034, PRO-058 |
| [`server-wiring.md`](server-wiring.md) | Provider-neutral deployment: Data Protection, server wiring (health checks, preStop, shutdown, allowed origins), retrying a tool call, refusals in the server log | HST, PRO-006, PRO-019 |
| `client-contract.md` | Polling, `pollInterval`, retryable errors, backoff with jitter, `terminal_reason` and resubmission | PRO, DD-2, F7 |
| [`postgresql.md`](postgresql.md) | Two logins, migrate before the servers, connection budget, PgBouncer | PG, §5.5, §9.4 |
| [`sqlserver.md`](sqlserver.md) | RCSI, ADR, two logins, connection budget, Azure SQL tier limits (S1: 90 concurrent requests) | SQL, §5.5, §9.4 |
| [`signal-broker.md`](signal-broker.md) | The optional Azure Service Bus broker: what it changes, broker mode and polling mode (scheduled leader, idle back-off), with PostgreSQL and SQL Server/Azure SQL, limited wake-ups and merged leader messages, when broker mode is worth it (measured), message volume, sizing and upgrading, entities and roles, outages, the samples' settings | SBR, HST-045, HST-046, CTL-059..CTL-069, REF-040, DD-14, DD-15 |
| [`authentication.md`](authentication.md) | Bearer-token flow, host duties vs library, default owner, owner options, replayed run's user, Entra ID and generic OIDC notes, checklist, not-verified list | REF-015..REF-025, HST-030, HST-038, PRO-051, PRO-060 |
| [`data-protection.md`](data-protection.md) | Optional request protection, custom protector, key ring stores, protecting keys with Key Vault, rotation, backup, other stored data, checklist | REF-010, REF-026..REF-028, HST |
| [`monitoring.md`](monitoring.md) | Exporting the metrics (OTLP collector, Azure Monitor, Prometheus), the metric list by purpose, the suggested alerts, broker-mode notes | REF-041, REF-042, TEL, §12 |
| `operations.md` | What to watch and alert on, the DD-1 budget, measuring failover and sizing the lease | TEL, §10, §12 |
| `hosts.md` | Azure Container Apps, systemd, Windows Service; sizing the grace period; why not IIS | REF-006, REF-007, DD-1 |
