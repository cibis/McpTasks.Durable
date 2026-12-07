# 14 Roadmap

Most of v1 is implemented; CI chaos and load runs are not (see [known issues](../known-issues.md)).

| Phase | Content |
|---|---|
| **v1** | Queue, admission and claim; instance loop; heartbeat, watchdog and control-plane isolation; leader reaper and cleaner; atomic move to `finished_tasks`; delivery claim with slot gating; drain sequence and probe split; `terminal_reason`; finished-task cache; PostgreSQL and SQL Server provider packages with schema scripts and table tuning; conformance suite on both; Compose reference; chaos matrix and load tests in CI. |
| **v1.x** | Signal bus and shared running-status cache behind new interfaces (DD-3); per-owner running limit in the claim for fairness; partition scripts for `finished_tasks`; history export job; evaluate a notification relay (F7). |
| **Only if a trigger fires** | In order: `[Retryable]` requeue with attempt fencing and idempotency keys; separate API and worker Deployments; `[Resumable]` tools with checkpoints and released waits; Durable Task Framework and Temporal adapters. |
| **Conditional** | If the SDK offers a public hook to run a stored task: replace the in-process replay (DD-9). |
| **Deferred** | Read replicas; multiple regions. |
