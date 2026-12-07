# PostgreSQL provider (`postgresql`)

Implements the Storage provider contract for PostgreSQL 14+: the thirteen dialect statements, the
schema scripts with table tuning, guardrails, diagnostics, and `o.UsePostgreSql(…)`.

## Read for a task
- Spec: `docs/specs/postgresql.md` (PG-*), plus the STO rows the statement implements in
  `docs/specs/storage.md`.
- The contract to implement: `src/McpTasks.Durable/Storage/Contracts/README.md`.
- Reference SQL per statement: `docs/architecture/05-data-model.md` (move, indexes, tuning) and
  `06-flows/6.3-instance-loop.md` (poll, claim), `6.4` (answer, delivery), `6.6` (heartbeat, reaper).
- Connection budget and PgBouncer: `docs/architecture/09-load-and-capacity.md` §9.4.

## Contracts
- **Owns:** the public `UsePostgreSql` extensions (`PublicAPI.*.txt`); everything else is consumed
  through Storage's contract. Implements `ITaskStorageProvider`.
- **Uses:** Storage contracts; Hosting `DurableTasksOptions` (extension method).

## Must never break
- PgBouncer transaction mode on the main pool: no advisory locks, LISTEN/NOTIFY or session state (PG-006).
- Server-side `statement_timeout`: data 5 s, control 2 s (PG-005).
- Same guarantees as SQL Server for every statement — the conformance suite runs on both.

## Layout
Root: provider and extension · `Dialect/` the thirteen statements · `Schema/` `V0001__*.sql`
(embedded) and the apply runner · `Connections/` per-plane connection strings · `Guardrails/` empty
(no PostgreSQL startup check) · `Diagnostics/` cleanup debt and oldest transaction.
