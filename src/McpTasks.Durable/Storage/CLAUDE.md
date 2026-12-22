# Storage module (`storage`)

Owns the data model and the contract every provider (PostgreSQL, SQL Server and Azure SQL)
implements: the thirteen-statement dialect, connection planes, startup checks, diagnostics.
Implements the shared (non-dialect) SQL statements, the read path and the finished-task cache.

## Read for a task
- Spec: `docs/specs/storage.md` (STO-*).
- Tables, the move, read order, indexes: `docs/architecture/05-data-model.md`.
- Which columns are not needed, and why: same file §5.1. Decisions: DD-6, DD-7.
- Reads of the scheduled leader (STO-056…059): DD-15.

## Contracts
- **Owns:** `Contracts/` — `ITaskStorageProvider`, `ITaskDialect`, `ConnectionPlane`, task
  vocabulary records, `ITaskReader`, `ITaskStatements`, `IControlStatements`; and the **logical
  schema** (spec STO-001…006).
  See `Contracts/README.md`. Most-used contracts in the repo: change with care.
- **Uses:** Hosting public enums (`TaskTerminalStatus`, `TaskTerminalReason`); Telemetry names.

## Must never break
- Ending a task is one move; the first delete wins (STO-010, STO-011).
- A task is always in exactly one table (STO-014).
- Database clock for every lease and TTL comparison (STO-016).
- Nothing provider-specific outside provider packages (STO-031).

## Layout
`Contracts/` · `Shared/` shared statements · `Read/` reader + finished-task cache. Connection factories per plane are the provider's
(`ITaskStorageProvider`).
