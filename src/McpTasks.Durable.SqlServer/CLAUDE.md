# SQL Server provider (`sqlserver`)

Implements the Storage provider contract for SQL Server 2019+, Azure SQL Database and Managed
Instance: the thirteen dialect statements, schema scripts with clustering and filtered indexes,
guardrails (RCSI, `OUTPUT … INTO` target), diagnostics, and `o.UseSqlServer(…)`. Ids are
`uniqueidentifier` and times `datetime2(6)` UTC, because the shared statements bind and read them so.

## Read for a task
- Spec: `docs/specs/sqlserver.md` (SQL-*), plus the STO rows the statement implements in
  `docs/specs/storage.md`.
- The contract to implement: `src/McpTasks.Durable/Storage/Contracts/README.md`.
- Reference SQL: `docs/architecture/05-data-model.md` (move, §5.5 SQL Server tuning) and
  `06-flows/6.3-instance-loop.md` (claim with `REPEATABLEREAD` / `READPAST`), `6.6` (reaper notes).
- Open question on editions and Azure tiers: `docs/architecture/15-open-questions.md` Q2. Azure SQL Database is verified; Managed Instance is not.

## Contracts
- **Owns:** the public `UseSqlServer` extension (`PublicAPI.*.txt`); everything else is consumed
  through Storage's contract. Implements `ITaskStorageProvider`.
- **Uses:** Storage contracts; Hosting `DurableTasksOptions` (extension method).

## Must never break
- `finished_tasks` has no FKs, triggers or CHECKs (SQL-004) — the move depends on it.
- RCSI required; the instance check in the claim needs `REPEATABLEREAD` (SQL-002, SQL-003).
- Batches below lock escalation: 500 / 1 000 (SQL-009).
- Control connections in their own pool (`Application Name`) with `LOCK_TIMEOUT` of
  `ControlStatementTimeout` (default 2000 ms), `DEADLOCK_PRIORITY HIGH` (SQL-006, SQL-007).

## Layout
Root: provider and extension · `Dialect/` the thirteen statements · `Schema/` `V0001__*.sql`
(embedded) and the apply runner · `Connections/` per-plane connection strings · `Guardrails/`
startup checks · `Diagnostics/` version store and oldest transaction.
