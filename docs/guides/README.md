# User guides

Owned by the `reference` module. Each guide is task-oriented and links back to specs rather than
restating them. Of the guides in the table only `getting-started.md`, `postgresql.md`, `sqlserver.md`,
`signal-broker.md`, `authentication.md` and `data-protection.md` are written.

| Guide | Content | Source |
|---|---|---|
| [`getting-started.md`](getting-started.md) | Install, a tool, registration, migrate and run, calling it, failures, the steps before real users | REF-037 |
| `client-contract.md` | Polling, `pollInterval`, retryable errors, backoff with jitter, `terminal_reason` and resubmission | PRO, DD-2, F7 |
| `postgresql.md` | Version, table settings, PgBouncer, connection budget, dedicated cluster advice | PG, §5.5, §9.4 |
| `sqlserver.md` | RCSI, ADR, Azure SQL tier limits (S1: 90 concurrent requests), version store, partitioning above 500 k tasks/day | SQL, §5.5, §9.4 |
| [`signal-broker.md`](signal-broker.md) | The optional Azure Service Bus broker: what it changes, broker mode and polling mode (scheduled leader, idle back-off), with PostgreSQL and SQL Server/Azure SQL, entities and roles, outages, the samples' settings | SBR, HST-045, HST-046, CTL-059..CTL-069, REF-040, DD-14, DD-15 |
| `authentication.md` | Bearer-token flow, host duties vs library, default owner, owner options, replayed run's user, Entra ID and generic OIDC notes, checklist, not-verified list | REF-015..REF-025, HST-030, HST-038, PRO-051, PRO-060 |
| `data-protection.md` | Optional request protection, custom protector, key ring stores, protecting keys with Key Vault, rotation, backup, other stored data, checklist | REF-010, REF-026..REF-028, HST |
| `operations.md` | What to watch and alert on, the DD-1 budget, measuring failover and sizing the lease | TEL, §10, §12 |
| `hosts.md` | Azure Container Apps, systemd, Windows Service; sizing the grace period; why not IIS | REF-006, REF-007, DD-1 |
