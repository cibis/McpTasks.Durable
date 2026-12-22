# 10 Timing model and defaults

The timers are related: the self-fence threshold must sit below the lease, and the database's
failover must fit below the self-fence threshold. **Measure your provider's failover and size the
lease first.**

```
Managed failover   often < 60 s (measure yours)
Lease              90 s, database clock
Self-fence         75 s = lease − 3 heartbeats
No-failure outage  ≈ 70 s = self-fence − 1 heartbeat
Reaper grace       10 s
Heartbeat / reaper 5 s
Instance loop      0.5 s (claim at least every 1 s)
```

| Setting | Default | Rule |
|---|---|---|
| Heartbeat interval | 5 s ± 20 % | Dedicated thread and connection; one UPDATE per instance regardless of task count. |
| Lease | 90 s | ≥ measured failover + 4 × heartbeat; at least 6 heartbeats. |
| Self-fence after | 75 s | = lease − 3 × heartbeat, from the start of the last successful heartbeat. Startup guardrail enforces it. |
| Reaper tick (leader) | 5 s ± 20 % | Acts only with its own heartbeat within 10 s. |
| Reaper reconnection grace | 10 s | ≥ 2 × heartbeat after the leader's own connection recovers. |
| Instance loop | 500 ms ± 20 % | Upper bound on cancel and answer latency. |
| Claim | each tick while work is found, else 1 s; ≤ 16 per batch | Upper bound on queue pick-up latency. |
| Claim, broker mode | on a wake-up, at least 500 ms after the start of the last claim; again at once only after a full claim | CTL-054. Lets one claim take what is queued. |
| Wake-ups sent (broker mode) | per tool: one at once, then at most one per 500 ms, and one more for every 16 announced tasks | SBR-013, SBR-014. A wake-up held by the limiter is sent within 500 ms. |
| Leader messages sent (broker mode) | collected for 500 ms, up to 100 signals in one message | SBR-015, SBR-017. The leader learns of a task up to 500 ms late. |
| Wake-up check (leader, broker mode) | every 10 s, for tasks queued 30 s or more | CTL-063. A lost wake-up is found 30 to 40 s after the task was queued. |
| Running / waiting slots | 50 / 200 per instance | `MaxConcurrentTasks` / `MaxWaitingTasks`. |
| Admission statistics refresh | 5 s | Depth, oldest queued age, drain rate over 15 min. |
| `AdmissionMaxWait` | min(TTL ÷ 2, 30 min) | Skipped with fewer than 10 claims in the window. |
| `MaxQueuedPerOwner` | 100 | Per owner, fleet-wide. |
| `MaxQueuedTasks` | 10 000 | Hard cap, fleet-wide. |
| `pollInterval` | queued 5–30 s, spread (PRO-017); running 1 / 2 / 5 s; waiting 5 s | §6.2. |
| `tasks/get` rate limit | 5/s, burst 20 | Per owner, per instance. |
| Status-message writes | on change; else ≤ 1 per 15 s | Per task, coalesced in memory. |
| `MaxInputWait` | 60 min | A held wait past this fails as `input_timeout`. |
| Statement timeouts | control 2 s · data 5 s | PostgreSQL: `statement_timeout`, `idle_in_transaction_session_timeout` 10 s. SQL Server: command timeout with `XACT_ABORT ON`; `LOCK_TIMEOUT` 2 s on control connections. |
| Data-plane shedding | pool wait > 2 s | Retryable error with `retryAfterSeconds`. |
| Final-move retry | 0.5 s → 5 s backoff | Until the self-fence deadline, at most the self-fence time after the first failure (EXE-037). |
| Termination grace period | 30 s | `TerminationGracePeriodSeconds`; set it to the platform's value. |
| preStop delay | 15 s | `PreStopDelaySeconds`. |
| Drain deadline | grace − 15 s | Leaves time to cancel, move and exit. |
| Cleaner (leader) | every 60 s; batches of 1 000 until done, ≤ 30 s | Up to ~60 000 rows/min. |
| Result size limit | 1 MiB | Larger results are returned as links by the tool. |
| `FinishedRetention` | = task TTL (24 h) | At most 30 days; never below the TTL. |

## Resulting guarantees

- Cross-instance cancel: within ~0.6 s while the owner is healthy. Answers: the same, or as soon as
  a running slot frees.
- Queued work: picked up within ~1 s by any instance with a free slot.
- Crashed instance's running tasks failed: within lease + reaper tick ≈ 95–100 s, at any fleet size.
- Partitioned instance stops its tools: within 75 s of its last successful heartbeat, before any
  peer can reap it.
- Database outage under ~70 s: no task fails.
- A slow but reachable database fences nobody while one heartbeat completes every 75 s.
- Accepted work is expected to start within `AdmissionMaxWait`.

## Behaviour on Azure Container Apps

- `az containerapp revision restart` starts the new replicas first and signals the old ones late (45 s or
  more after the restart), so the drain window starts late: a task that must be seen ending `drained` has to
  outlast the grace period plus 240 s.
- A scale change creates a new revision that replaces every replica, so scaling in by exactly one replica
  cannot be provoked from the CLI; the revision restart is the planned-stop test there.
- There is no way to kill or pause a single replica, so crash and pause scenarios stay local.
- The platform (not the library) sets the stop timeout: set `TerminationGracePeriodSeconds` to the value the
  app is deployed with.
