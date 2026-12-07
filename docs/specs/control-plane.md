# ControlPlane — spec (CTL)

Heartbeat and self-fence watchdog, instance loop (poll, reconcile, deliver, claim, admission
statistics), leader duties (reaper, cleaner), drain sequence. Code:
`src/McpTasks.Durable/ControlPlane/` with sub-folders `Heartbeat/`, `InstanceLoop/`,
`Leader/`, `Drain/`. Contracts: `ControlPlane/Contracts/README.md`.

## Isolation

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-001 | Heartbeat and watchdog MUST run on dedicated threads (not the .NET thread pool), the heartbeat with a dedicated non-pooled connection and synchronous calls. A heartbeat or registration call under way MUST NOT block the watchdog. Instance loop and leader duties MUST each use their own control connection. | DD-8 | unit, LT-L2 |
| CTL-002 | While the server answers, control statements MUST time out after `ControlStatementTimeout` (default 2 s). When it does not, each round trip is bounded by the provider's client-side limit, which is longer (STO-046); ControlPlane MUST NOT rely on a call returning within 2 s. | DD-8, §10, STO-046 | provider |
| CTL-003 | Saturation of the main pool or thread pool MUST NOT delay heartbeats. | L1 | LT-L2 |

## Registration, heartbeat, fence

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-010 | At startup the instance MUST register a row with a new random `instance_id`, `state = active`, a lease on the database clock and its labels (the configured instance labels as a JSON object; none when none are configured). Registration MUST NOT start before the host's `StartAsync`, MUST NOT delay it, and MUST be retried every heartbeat interval until it succeeds. | §5, §6.6, HST-022 | provider |
| CTL-011 | Every 5 s ± 20 % (`HeartbeatIntervalSeconds`, start to start, one at a time) the heartbeat MUST extend the lease (`Lease`, default 90 s) and report `claims_15m`, the number of tasks this process claimed in the last 15 minutes under any registration, conditioned only on `state = active` — an expired but not-dead lease is renewed. | §6.6, F1 | provider, CH-06 |
| CTL-012 | A heartbeat that updates zero rows MUST fence the instance. | §6.6 | unit, CH-04 |
| CTL-013 | The watchdog MUST record the monotonic **start** time of each successful heartbeat and fence when `SelfFenceAfter` (75 s) passes without one, also while a heartbeat statement has not returned. A successful registration counts as a successful heartbeat. | §6.6, F2 | unit, CH-08 |
| CTL-014 | Fencing MUST: cancel all registry entries (Execution), mark the instance not ready, stop claiming, make Protocol refuse calls. Fence time is exposed as the self-fence deadline. | §6.6 | unit, CH-04 |
| CTL-015 | After a fence, once the database is reachable, the instance MUST set its old row to `dead` / `fenced`, register a new `instance_id` and become ready. It MUST NOT move its own old tasks (the reaper does). | §6.6 | provider, CH-07 |
| CTL-016 | The heartbeat thread MUST record a tick timestamp on every iteration, independent of database success (liveness signal). | §11.3 | unit |
| CTL-017 | Each registration that replaces a fenced one MUST count one instance restart (`mcptasks.instance.restarts`) with `cause` = `fence`. The first registration of a process and a fence not followed by a registration count none. | §12, DD-1, TEL-002 | unit |

## Instance loop

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-020 | Every 500 ms ± 20 % the loop MUST run one statement returning this instance's active task IDs and their pending (answered, undelivered) request IDs. | §6.3 | provider |
| CTL-021 | A registry entry created **before** the poll started whose task is absent from the result MUST have its token cancelled. | §6.3, F2 | unit, CH-01 |
| CTL-022 | Pending answers MUST be handed to Execution for delivery before any claim. | §6.3, L6 | unit |
| CTL-023 | The loop MUST claim only if running < `MaxConcurrentTasks`, held waits < `MaxWaitingTasks`, no answered task is waiting for a slot, and the instance is not draining or fenced. | §6.3 | unit |
| CTL-024 | Claim frequency: every tick while the last claim returned rows, otherwise once per second (`IdleClaimInterval`). Batch size ≤ min(free slots, 16, `ClaimBatchSize`). Only tools this instance has (none: no claim); FIFO by `queued_at`. | §6.3, §10 | unit, CH-14 |
| CTL-025 | The claim MUST hold a share lock on the instance's own `active` row for the transaction; if the row is not active the claim MUST roll back and the instance fence. Tasks returned by a claim whose registration has since ended (fenced, replaced or past its self-fence deadline) MUST NOT be started. | §6.3, F4 | provider, CH-05 |
| CTL-026 | No task MUST ever be claimed by two instances. | §7 | CH-15 |
| CTL-027 | A claimed request whose `tool_version` this instance cannot parse: handling is not yet specified (`docs/known-issues.md`). | §6.3 | **Open** |
| CTL-028 | Every 5 s the loop MUST refresh admission statistics: queue depth, oldest queued age, drain rate = Σ `claims_15m` over active instances ÷ 900 s, plus the claim count in the window. | §6.1 | provider |
| CTL-029 | For each task a committed claim returns, the loop MUST record its queued duration (STO-047) once as `mcptasks.queue.wait`, also for a task that is then not started (CTL-025). A task without a reported duration records nothing, not zero. | §12, TEL-002 | unit |
| CTL-050 | A task that the poll (CTL-020) shows as owned by the polled registration, and that had no registry entry before that poll began, MUST be handed to Execution as abandoned (EXE-039) with the polled instance ID: once per task and poll, on every poll that shows it so, and only while that registration is still current. Tasks a claim returned and CTL-025 forbids to start are covered only by this, if the current registration still owns them. | §6.3, §7, EXE-038, EXE-039 | unit |

## Leader duties

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-030 | Each tick an instance MUST check whether it has the lowest `instance_id` among active rows with an unexpired lease; only then it runs the reaper and the cleaner. No lock is taken. | §6.6 | provider |
| CTL-031 | The reaper MUST run every 5 s ± 20 % (`ReaperInterval`) and only if the leader's own heartbeat succeeded within 10 s (`ReaperHeartbeatWindow`, from its start) and its own connection has been back for at least 10 s (`ReaperReconnectGrace`, from the first leader check that succeeded after start or after a failed leader step). Both MUST hold before each reaper statement. | §6.6, F1 | unit, CH-07 |
| CTL-032 | Reaper step 1 MUST mark `active` instances with an expired lease as `dead` / `expired`. | §6.6 | provider, CH-03 |
| CTL-033 | Reaper step 2 (the only orphan path) MUST move every claimed task whose owner has no active row, with reason from the owner's `dead_reason` (`expired` → `instance_dead`, `fenced` → `fenced`, `drained` → `drained`; missing row → `instance_dead`), in batches. | §6.6, F4 | provider, CH-03, CH-05 |
| CTL-034 | Reaper step 3 MUST move tasks past `expires_at` (queued, running or waiting) as `failed` / `ttl`, in batches. | §6.6 | provider |
| CTL-035 | Reaper step 4 MUST delete dead instance rows that have no claimed tasks left. | §6.6 | provider |
| CTL-036 | The cleaner MUST run every 60 s (`CleanerInterval`), deleting finished tasks past `delete_after` in batches of 1 000 (`CleanerBatchSize`, never more), repeating until none are due (a batch comes back short) or 30 s (`CleanerTimeBudget`) have passed. A failed leader step (CTL-031), a batch of the run or a reaper tick between two batches, MUST also end the run: no further batch of it is deleted, even if the instance is leader again by then, and the cleaner goes on with its next run, once the instance is leader. A cleaner run MUST NOT hold the reaper back by more than one batch. | §6.6, L7 | unit, provider, LT-L7 |
| CTL-037 | Crash detection: a crashed instance's running tasks MUST be failed within lease + reaper tick (≈ 95–100 s) at any fleet size. | §10 | CH-03 |
| CTL-038 | After each batch of reaper step 3 the leader MUST count `mcptasks.tasks.terminal` (`failed` / `ttl`) once for each task the batch moved. | §12, TEL-004 | unit |
| CTL-039 | After each cleaner run, also one ended by a failure, the instance MUST, once it is leader, count the backlog once (STO-048), as a step of its own that follows a reaper tick that has fallen due, and supply it as the source of `mcptasks.cleaner.backlog`. The source MUST be set once, at startup, and MUST NOT do I/O. It MUST report nothing while the instance is not leader, before the first count, and after a failed count; a value counted before the leadership was lost or a leader step failed MUST NOT be reported again. A failed count statement MUST NOT count as a failed leader step (CTL-031). | §12, L7, TEL-002 | unit |
| CTL-047 | After each batch of reaper step 2 the leader MUST count `mcptasks.tasks.terminal` (`failed`) once for each task the batch moved, with the reason the task was moved with (`instance_dead`, `fenced` or `drained`, as the sweep reports them, STO-030). Step 2 repeats while a batch is full over the three reasons together. | §12, TEL-004, CTL-033 | unit |
| CTL-049 | After each call of reaper step 2 or step 3 that returns, the leader MUST hand every task the batch moved, once each, to Execution for the terminal callback (EXE-036, HST-031), with the instance ID of the leader that made the move, also when it may no longer reap (CTL-031) or is asked to stop right after the call. It MUST NOT wait for the callbacks or read the database for them. Callbacks are best effort: a call that failed hands over nothing, even if its moves committed, and nothing is handed over again. | §11.2, DD-7, HST-031, STO-050 | unit |

## Drain

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-040 | On drain start (preStop): mark not ready, stop claiming. | §6.8 | unit, CH-09 |
| CTL-041 | During drain the heartbeat and instance loop MUST keep running; answers are still delivered; running tasks may finish. | §6.8 | CH-09 |
| CTL-042 | At the drain deadline (drain start + `TerminationGracePeriodSeconds`, default 30, − `DrainSafetyMargin`, default 15 s; never before the start; monotonic clock) the instance MUST ask Execution to cancel and move remaining tasks as `drained`, then set its row `dead` / `drained`, then let the process exit. The moves have one third of `DrainSafetyMargin` (5 s); then they are cancelled and the row is marked without waiting for them. | §6.8, HST-016 | unit, CH-09 |
| CTL-043 | A drain MUST NOT affect queued tasks. | §6.8 | CH-09 |
| CTL-044 | A host stop MUST begin the drain, if none has started, with the same deadline, and wait until the row is marked, for as long as the host's shutdown token allows. | §6.8, HST-016 | unit |
| CTL-045 | Once the moves are over, no further heartbeat or registration MUST start, and the row MUST be marked after the attempt under way, retried every heartbeat interval until it succeeds; a row then found not active MUST NOT fence the instance. A marked instance is not active and does not register again. An instance fenced at that time marks its row `fenced` (CTL-015); one that never registered has no row to mark. | §6.8 | unit |
| CTL-046 | The start of the drain MUST count one instance restart (`mcptasks.instance.restarts`) with `cause` = `drain`, once however often the drain is begun. `drain` and `fence` (CTL-017) are the only causes; a crashed process counts none. | §12, DD-1, TEL-002 | unit |
| CTL-048 | A host stop MUST NOT wait longer than `ControlStatementTimeout` (real time) for a leader step under way once the leader duties are asked to stop: a cancelled round trip may not be interrupted and then ends only at the provider's client-side limit (STO-046, STO-049). Such a step ends on its own, and whatever it then fails with MUST NOT escape. | §6.8, STO-049 | unit |
