# ControlPlane — spec (CTL)

Heartbeat and self-fence watchdog, instance loop (poll, reconcile, deliver, claim, admission
statistics), leader duties (reaper, cleaner), drain sequence. Code:
`src/McpTasks.Durable/ControlPlane/` with sub-folders `Heartbeat/`, `InstanceLoop/`,
`Leader/`, `Drain/`, `Broker/` (broker mode). Contracts: `ControlPlane/Contracts/README.md`.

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
| CTL-020 | Every 500 ms ± 20 % (`InstanceLoopInterval`; longer only during the idle back-off of CTL-069) the loop MUST run one statement returning this instance's active task IDs and their pending (answered, undelivered) request IDs. | §6.3, DD-15 | provider |
| CTL-021 | A registry entry created **before** the poll started whose task is absent from the result MUST have its token cancelled. | §6.3, F2 | unit, CH-01 |
| CTL-022 | Pending answers MUST be handed to Execution for delivery before any claim. | §6.3, L6 | unit |
| CTL-023 | The loop MUST claim only if running < `MaxConcurrentTasks`, held waits < `MaxWaitingTasks`, no answered task is waiting for a slot, and the instance is not draining or fenced. | §6.3 | unit |
| CTL-024 | Claim frequency: every tick while the last claim returned rows, otherwise once per second (`IdleClaimInterval`), and at most once per tick when the idle back-off (CTL-069) makes ticks longer than that. Batch size ≤ min(free slots, 16, `ClaimBatchSize`). Only tools this instance has (none: no claim); FIFO by `queued_at`. | §6.3, §10 | unit, CH-14 |
| CTL-025 | The claim MUST hold a share lock on the instance's own `active` row for the transaction; if the row is not active the claim MUST roll back and the instance fence. Tasks returned by a claim whose registration has since ended (fenced, replaced or past its self-fence deadline) MUST NOT be started. | §6.3, F4 | provider, CH-05 |
| CTL-026 | No task MUST ever be claimed by two instances. | §7 | CH-15 |
| CTL-027 | A claimed request whose `tool_version` this instance cannot parse: handling is not yet specified (`docs/known-issues.md`). | §6.3 | **Open** |
| CTL-028 | In polling mode, every 5 s (`AdmissionStatisticsInterval`, measured from the start of the previous refresh, on its own schedule: the idle back-off of CTL-069 MUST NOT delay it) the loop thread MUST refresh admission statistics (broker mode: on demand, CTL-068): queue depth, oldest queued age, drain rate = Σ `claims_15m` over active instances ÷ 900 s, plus the claim count in the window. | §6.1 | provider |
| CTL-029 | For each task a committed claim returns, the loop MUST record its queued duration (STO-047) once as `mcptasks.queue.wait`, also for a task that is then not started (CTL-025). A task without a reported duration records nothing, not zero. | §12, TEL-002 | unit |
| CTL-050 | A task that the poll (CTL-020) shows as owned by the polled registration, and that had no registry entry before that poll began, MUST be handed to Execution as abandoned (EXE-039) with the polled instance ID: once per task and poll, on every poll that shows it so, and only while that registration is still current. Tasks a claim returned and CTL-025 forbids to start are covered only by this, if the current registration still owns them. | §6.3, §7, EXE-038, EXE-039 | unit |

## Leader duties

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-030 | In polling mode (broker mode: the scheduled leader, CTL-059…066, instead of CTL-030, CTL-036's 60 s interval and CTL-058) each tick an instance MUST check whether it has the lowest `instance_id` among active rows with an unexpired lease; only then it runs the reaper and the cleaner. No lock is taken. | §6.6 | provider |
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
| CTL-056 | ~~The leader MUST skip what the provider's store does by itself (`ITaskStorageProvider.Housekeeping`, STO-052): reaper step 1 (CTL-032) with `LeaseExpiry`, step 4 (CTL-035) with `InstanceRecordDeletion`, and the cleaner with its backlog count (CTL-036, CTL-039) with `FinishedTaskDeletion`; the backlog source then reports nothing. Steps 2 and 3 (CTL-033, CTL-034) MUST always run. With `None` (the SQL providers) every step runs as before.~~ Withdrawn with STO-052: the leader runs every reaper step and the cleaner. | DD-13, DD-14, STO-052 | — |
| CTL-057 | In broker mode, after each call of reaper step 2 or step 3 that returns, the leader MUST send `Ended` (CTL-051) to the owner of every moved task whose owner is reported (STO-055), after the hand-over of CTL-049 and also when it may no longer reap. A failed send MUST be logged only: it fails no leader step and is not repeated. Without a broker nothing is sent. | DD-14, STO-055 | unit |
| CTL-058 | ~~In broker mode the leader MUST, at most once every 30 s, after its reaper, announce one wake-up for each tool of `ITaskToolCatalog` when the latest admission statistics (CTL-028) show a queue depth above 0 and an oldest queued age above 30 s. It MUST NOT read the database for it; a failed announce is logged and ends that pass.~~ Withdrawn: the scheduled leader's wake-up checks (CTL-063) replace it. | DD-14, DD-15 | — |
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

## Broker mode

An `IMcpTaskSignalBroker` registered in DI (HST-045, HST-046) switches the instance to broker mode.
Without one, nothing in this section applies and the instance behaves as specified above.

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-051 | ControlPlane MUST register one `ISignalPublisher` (for Protocol and the leader). With a broker it is enabled: `AnnounceWorkAsync(toolName)` announces a wake-up for that tool and `NotifyAsync(instanceId, signal)` sends the signal to that instance, each completing when the broker accepted it and throwing when it did not. Without a broker it is disabled and every call completes at once without doing anything. Its further members: CTL-067. | DD-14 | unit |
| CTL-052 | Exactly one of two coordinators MUST feed the executor, on its own thread: without a broker the instance loop (CTL-020…029, CTL-050), unchanged; with a broker the broker coordinator (CTL-053…055), which runs no periodic poll statement. | DD-14 | unit |
| CTL-053 | The broker coordinator MUST, for each new registration, subscribe to the signals for its `instance_id` and then run the poll statement (CTL-020) once, acting on its result as CTL-021, CTL-022 and CTL-050 say; likewise after the broker answers again following a failure. On `Cancelled` or `Ended` for a task it MUST cancel the task's registry entry; on `Answered` it MUST hand the answer to Execution (EXE-021) and, while Execution does not take it because the task waits for a running slot, hand it over again once a running slot is free, before any claim, until it is taken or the task no longer runs here. When, after that hand-over, an answered task still waits for a running slot (`AnswersWaitingForSlot` > 0) while one is free (such as an answer given on this instance, of which no signal tells, PRO-033, PRO-074), it MUST run the poll statement once more and hand over the answers it shows, before any claim. Signals arriving while the registration they were sent to is not current MUST be ignored. | DD-14, CTL-022 | unit |
| CTL-054 | The broker coordinator MUST claim (the claim of CTL-024 and CTL-025, all tools, FIFO) only when CTL-023 allows it and the tool catalog is not empty, and then: (a) after taking a wake-up, which it waits for at most 5 s and only while it may claim; (b) again at once while the last claim returned tasks, also when that claim was followed by a wait for a free slot. It MUST NOT claim because of the admission statistics, and refreshes them only on demand (CTL-068). Queued work whose wake-up was lost is announced again by the leader (CTL-063). | DD-14, DD-15 | unit |
| CTL-055 | When the broker calls of the coordinator (receive, subscribe) have failed for 30 s without one succeeding, the instance MUST claim nothing except after a wake-up it took, and MUST report not ready: `IInstanceState.DatabaseLastReachable` reports no later time than the first failure, so the readiness check (HST-021) fails. Running tasks continue. The first broker call that succeeds again ends this, and CTL-053's poll follows. | DD-14, HST-021 | unit |
| CTL-067 | `ISignalPublisher` MUST also offer `SendToLeaderAsync(signal)`, which sends the signal on the broker's leader channel (HST-049), completing when the broker accepted it and throwing when it did not (disabled: does nothing), and `TaskEnqueued()`, which Protocol calls after each enqueue on this instance in both modes: in memory, never blocking or throwing, it ends the idle back-off of CTL-069 (broker mode: no effect). Protocol sends `TaskQueued` (task id, tool name, `expires_at`) through `SendToLeaderAsync` after each enqueue and logs a failure only. | DD-15, HST-049 | unit |
| CTL-068 | In broker mode the admission statistics MUST NOT be refreshed periodically. A read through `IAdmissionStatisticsSource` that finds none, or finds them at least `AdmissionStatisticsInterval` (5 s) old, MUST ask the broker coordinator for a refresh, without blocking and returning what it holds; the coordinator refreshes (operation 9, as CTL-028) before its next step, ending a wait for a wake-up early for it, and not when a refresh has meanwhile made them fresh. The queue gauges read the held statistics and ask for none. An instance whose statistics nobody reads runs no statistics statement. | DD-15, PRO-005 | unit |
| CTL-070 | In broker mode an instance MUST report not ready from each registration until the broker coordinator's first `SubscribeAsync` for that registration has succeeded: `IInstanceState.DatabaseLastReachable` reports nothing until then, so the readiness check (HST-021) fails. A subscribe that keeps failing leads to CTL-055 after 30 s. Polling mode is unchanged. | DD-14, HST-021, SBR-012 | unit |

## Idle back-off (polling mode)

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-069 | After a tick in which the instance was registered, its poll showed no owned task, its claim (if one ran) returned none and no task was running or waiting here, the loop interval MUST double, up to 5 s (or `InstanceLoopInterval` when that is longer). Any other tick, and a `TaskEnqueued()` call (CTL-067), MUST set it back to `InstanceLoopInterval`; such a call during a longer interval MUST end the wait at once. Jitter (± 20 %) applies to the current interval. The back-off stretches only the ticks (poll and claim): the statistics refresh keeps its own interval (CTL-028), also while backed off, and runs between ticks without causing a poll or claim; the leader cycle is not affected. | DD-15 | unit |

## Scheduled leader (broker mode)

In broker mode the leader keeps timers in memory instead of the 5 s cycle (CTL-030, the 60 s cleaner
interval of CTL-036, CTL-058), using the reads STO-056…059 besides the reaper steps. Each timer on a database time fires 2 s after it, converted through the
database's now of the leader's latest read and the monotonic time since, never the local wall clock.
Every action is a conditional write or a read, so duplicate signals, stale timers and two leaders at
once are harmless. Every reaper statement still needs CTL-031; a timer that finds it unmet is tried
again after `ReaperInterval`. CTL-038, CTL-047, CTL-049 and CTL-057 apply to every reaper
step below.

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| CTL-059 | For each new registration an instance MUST read the live instances (active, lease ending after now) and the leader among them (lowest `instance_id`, as CTL-030) once. A non-leader MUST read again only at the leader's lease end + 2 s (after `ReaperInterval` when there is no leader), and becomes leader when a read names it. `IInstanceState.IsLeader` is true from that read until the instance stops leading. | DD-15, STO-056…059 | unit |
| CTL-060 | On becoming leader the instance MUST run the full check (CTL-065) and then subscribe to the leader channel (`SubscribeLeaderAsync`, HST-050; a failed subscribe is logged and tried again after `ReaperInterval`). Leader-channel signals MUST be handled on the leader's thread: `InstanceRegistered` for another instance → a lease check (CTL-061) at once; `TaskQueued` → that task's deadline (CTL-062) and wake-up check (CTL-063). When a read names another leader, or a leader step fails, the instance MUST stop leading: dispose the subscription, drop every timer and signal not yet handled, end a cleaner run, and look for the leader as CTL-059 (after a failure: after `ReaperInterval`). | DD-15, STO-056…059 | unit |
| CTL-061 | The leader MUST keep one lease check per other live instance, at its lease end + 2 s. A lease check reads the live instances: if the instance is among them it is checked again at its new lease end; if not, the leader MUST run the reaper steps of CTL-032, CTL-033, CTL-034 and CTL-035. Live instances without a lease check get one. | DD-15, STO-056…059 | unit |
| CTL-062 | The leader MUST keep one deadline per unfinished task, at its `expires_at` + 2 s, and run reaper step 3 (CTL-034) when it fires. | DD-15, STO-056…059 | unit |
| CTL-063 | The leader MUST check each queued task every 30 s: it reads the task; still queued → it announces one wake-up for the task's tool (a failure is logged only) and checks again in 30 s; claimed → no further check; gone → its deadline is dropped. | DD-15, STO-056…059 | unit |
| CTL-064 | The leader MUST run the cleaner (CTL-036, with the backlog count of CTL-039) at the earliest `delete_after` it read (+ 2 s), and at least every 10 minutes; after each run it reads the earliest `delete_after` again. A cleaner run MUST NOT hold a due timer back by more than one batch. | DD-15, STO-056…059 | unit |
| CTL-065 | The full check, on becoming leader and every 30 minutes (safety scan), MUST: read the live instances (another leader → stop leading, CTL-060) and set the lease checks anew; run the reaper steps of CTL-061; read every unfinished task and set the deadlines and wake-up checks anew; set the next cleaner run (CTL-064). | DD-15, STO-056…059 | unit |
| CTL-066 | After each registration, an instance MUST send `InstanceRegistered` with its `instance_id` on the leader channel, once; a failure is logged only. | DD-15, HST-049 | unit |
