---
paths:
  - "src/**/Dialect/**"
  - "src/**/Schema/**"
---

# Provider SQL

- The thirteen guarantee statements (STO-030) are the only provider-specific statements. Do not
  add a fourteenth without a change request to `storage`.
- Each statement must keep the guarantee described in its architecture flow (§5.2 move, §6.3 claim,
  §6.4 delivery, §6.6 heartbeat/reaper). Keep the conditional predicates exactly; they are the
  correctness mechanism (first delete wins, `instance_id = @me`, `state = 'active'`,
  `delivered_at IS NULL`).
- Database clock only (`now()`, `SYSUTCDATETIME()`); never pass the application's time for
  leases, TTLs or `delete_after`.
- Parameterise everything. Filtered-index predicates stay literals.
- Batch limits: reaper 500, cleaner 1 000 (lock escalation on SQL Server).
- Schema scripts: `Schema/V0001__<name>.sql`, idempotent, never edited after release — add a new
  version. Scripts include the table tuning in §5.5.
- The other provider has the same statement. Note in your change whether the other provider needs
  a matching change, and file `<other-provider>--<slug>.md` if so.
