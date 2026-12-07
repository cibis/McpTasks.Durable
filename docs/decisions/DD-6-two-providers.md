# DD-6 · Two providers, PostgreSQL and SQL Server; no SQLite

## Decision
v1 supports PostgreSQL 14+ and SQL Server 2019+, including Azure SQL Database and Azure SQL Managed
Instance. Both are first-class: every chaos and load test runs on both. There is no SQLite
provider; local development uses either database in Docker Compose or Testcontainers.

## Why
Teams run on both databases. SQLite would be a third code path used only for single-instance
development, with its own guardrail and timestamp format, and it could not exercise any
multi-instance path.

## How the cost is contained
Each statement that carries a guarantee is written once per provider, behind an internal dialect
class. There are **thirteen**: enqueue, claim, move, read, heartbeat, the delivery claim, the answer
write, the instance-loop poll, admission statistics, and the four reaper steps (mark dead, sweep,
TTL, delete instance rows). Everything else is shared code, and nothing provider-specific leaks into
the pipeline. The conformance suite runs the same assertions against both dialects.

## Consequences
Two SQL dialects, two tuning guides (§5.5), two startup guardrail sets, a CI matrix twice as wide.
SQL Server needs RCSI, a sequential clustered key and short batches to avoid lock escalation;
PostgreSQL needs autovacuum settings. Two provider packages keep each user's dependencies to the
database they use (§11.1).

## Revisit when
A third provider is requested; add it only with its own run of the full chaos and load matrix.
