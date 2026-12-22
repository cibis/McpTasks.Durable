# ControlPlane contracts

Owner: `control-plane`. Internal. One type per file in this folder.

| Contract | Shape (prose) | Used by | Spec |
|---|---|---|---|
| `IInstanceState` | Current `InstanceId`; `IsActive`, `IsFenced`, `IsDraining`, `IsLeader`; monotonic `LastHeartbeatStart` (start of the last successful heartbeat), `HeartbeatThreadLastTick`, `DatabaseLastReachable` (in broker mode, while the broker is reported unreachable, no later than the start of the outage: not ready, CTL-055), `SelfFenceDeadline`; `FenceToken`, cancelled on fence, one per registration. `IsActive` turns false once the drain has marked the row. Never blocks. | hosting (health), protocol (refuse when fenced), execution (final-move retry deadline) | CTL-010…016, CTL-030, CTL-042, CTL-055 |
| `IAdmissionStatisticsSource` | `TryGetLatest(out QueueStatistics, out age)`: latest statistics (Storage vocabulary) with their age; false before the first refresh. Never blocks. In broker mode a read that finds them missing or 5 s old asks for a refresh and returns what is held (on demand, no periodic refresh). | protocol, telemetry (gauges) | CTL-028, CTL-068 |
| `IDrainControl` | `BeginDrain()` for preStop, repeat calls ignored; monotonic `DrainDeadline`; `Completion` completes when the instance row is marked dead, or there is none to mark. | hosting | CTL-040…045 |
| `ITaskToolCatalog` | `ToolNames`: the tools this instance can run; in memory, never blocks; while empty nothing is claimed. Implemented outside ControlPlane. | protocol (implement) | CTL-024 |
| `ISignalPublisher` | `IsEnabled` (a broker is registered); `AnnounceWorkAsync(toolName, ct)` (a wake-up for that tool) and `NotifyAsync(instanceId, McpTaskSignal, ct)` (a signal for one instance), each completing when the broker accepted it and throwing when it did not. Disabled without a broker: every call completes at once and does nothing. `SendToLeaderAsync(McpTaskSignal, ct)`: a signal on the leader channel (Protocol: `TaskQueued` with task id, tool name and `expires_at` after each enqueue; failure logged only). `TaskEnqueued()`: in memory, never throws, both modes: Protocol calls it after each enqueue to end the polling loop's idle back-off. Both have a no-op default body. Thread-safe. | protocol (enqueue, cancel, answer), leader | CTL-051, CTL-067 |
| `ControlPlaneServiceCollectionExtensions` | `AddMcpTasksControlPlane()`: registers instance state, admission statistics, drain control, the signal publisher and the hosted service running the control-plane threads. | hosting (call), unit tests | HST-001 |

## Registration

The caller of `AddMcpTasksControlPlane()` also registers `ITaskStorageProvider`, Storage's
`IControlStatements` (`AddMcpTasksStorage`; register a fake before that call), Execution
(`AddMcpTasksExecution`), `IMcpTasksMetrics`, `ITaskToolCatalog`, the options and optionally a
`TimeProvider` (before the call).

`StartAsync` starts five threads and returns at once: the heartbeat watchdog, the heartbeat
statements, the instance loop (in broker mode the broker coordinator instead), the leader and the
drain. `IInstanceState.IsActive` turns true when
the registration succeeds. The hosted service is an `IHostedLifecycleService`: `StoppingAsync` begins
the drain; `StopAsync` begins it too if needed, waits for `Completion` as long as its token allows,
then stops the threads. A host stop therefore takes at least the drain window (grace period minus
`DrainSafetyMargin`, default 15 s); a test that does not want to wait sets
`TerminationGracePeriodSeconds` to 0 or cancels the token.

## Drain

At the deadline `ITaskExecutor.CancelAndFailAllAsync(Drained, token)` is called once. The token is
cancelled `DrainSafetyMargin / 3` (default 5 s) later if the call has not completed, and the drain
goes on without waiting for it. Then no further heartbeat or registration starts, and
`IControlStatements.MarkDead` is called once the attempt under way has ended.

## Time (unit tests)

Every time and wait of the control-plane threads comes from the registered `TimeProvider`. With
`TimeProvider.System` a thread times its own wait; with any other provider it waits for a one-shot
timer from `CreateTimer`. The exceptions: stopping waits at most `ControlStatementTimeout` of real
time for a heartbeat statement under way, and likewise for a leader step under way (CTL-048). The
threads are real: after advancing a fake clock, wait for the effect (a call on a fake, a property
change) before advancing again. Advance in steps no longer than the interval under test.

The leader check and the cleaner run through `IControlStatements.IsLeaderAsync`,
`DeleteDueFinishedTasksAsync` and, after each cleaner run, `CountDueFinishedTasksAsync`; the reaper
through the dialect. The leader passes each task a reaper move returns to `ITerminalNotifier.Notify`
on the leader thread (CTL-049). The instance loop takes a registry snapshot before each poll and
calls `ITaskExecutor.TryFailAbandoned` for the polled tasks absent from it (CTL-050); CTL-021 takes
its own snapshot after the poll.

The heartbeat runs through `ITaskStorageProvider.OpenHeartbeatConnection()`,
`ITaskStorageProvider.Heartbeat(…)` and `IControlStatements.Register` / `MarkDead`. A fake that
blocks one of these calls blocks only the statement thread: the watchdog still ticks and fences.

## Broker mode

Broker mode is on when `IMcpTaskSignalBroker` (Hosting) resolves from DI with `GetService`; there is
no other flag (HST-046). Without a broker nothing below applies and every thread behaves as before.

- The broker coordinator replaces the instance loop (CTL-052…055, CTL-071). It subscribes to the signals for
  its `instance_id`, runs `ITaskDialect.PollInstanceAsync` once per registration, after a broker
  outage and, only while the instance has a task of its own, at least every 30 s (CTL-071, catches a
  lost cancel or answer signal), and otherwise only the claim and, when a reader of `IAdmissionStatisticsSource` found them
  stale, the statistics refresh (CTL-068; such a read ends its wait for a wake-up early). Signals: `Cancelled` and `Ended` →
  `ICancellationRegistry.Cancel(taskId)`; `Answered` → `ITaskExecutor.TryDeliverAnswer`, handed over
  again while the task waits for a running slot. It calls `ReceiveWorkAsync` (at most 5 s) only while
  it may claim (CTL-023). A claim after a wake-up is held until 500 ms after the start of the previous
  claim when that began less than 500 ms earlier, so one claim takes what is queued; a claim is followed
  at once by another, on the same connection, only while it returned as many tasks as it asked for
  (CTL-054).
- Broker unreachable for 30 s: `IInstanceState.DatabaseLastReachable` reports no later than the start
  of the outage, so `/health/ready` fails (HST-021); nothing is claimed until a broker call succeeds.
- From each registration until the coordinator's subscribe for it succeeded,
  `IInstanceState.DatabaseLastReachable` reports null, so `/health/ready` fails (CTL-070).
- While an answer waits for a free running slot that no held answer took (one given on this instance,
  which no signal reports), the coordinator runs the poll statement once more and hands its answers
  over again (CTL-053).
- In broker mode the leader sends `Ended` through `ISignalPublisher` for
  each task operations 11 and 12 moved whose `ReapedTask.InstanceId` is set (CTL-057).
- In broker mode the scheduled leader (CTL-059…066) replaces the 5 s cycle. It keeps timers (lease
  checks, task deadlines, a 10 s wake-up check (tools with a task queued 30 s or more, CTL-063), clean-up, a 30-minute safety scan) and reads through
  `IControlStatements.ReadLiveInstancesAsync`, `ReadUnfinishedTasksAsync`, `ReadUnfinishedTaskAsync`
  and `ReadEarliestDeleteAfterAsync` (STO-056…059); the writes are the reaper's and the cleaner's. It
  subscribes to the leader channel (`IMcpTaskSignalBroker.SubscribeLeaderAsync`) while it leads, and
  every instance sends `InstanceRegistered` through `ISignalPublisher.SendToLeaderAsync` after each
  registration. The leader's handler of the leader channel is idempotent per signal (CTL-072): a
  `TaskQueued` or `InstanceRegistered` delivered again (merged messages, redelivery) only sets the
  same keyed timer again; it neither throws nor adds a timer. `SendToLeaderAsync` may complete a few
  hundred ms late; no control-plane timer depends on it. Non-leaders call `ReadLiveInstancesAsync` once per registration and again only at
  the leader's lease end (+ 2 s); `IsLeaderAsync` is not used in broker mode.

## Polling mode: idle back-off

While the instance owns no task, runs or holds none and its last claim found nothing, the instance
loop's interval doubles up to 5 s; any work or `ISignalPublisher.TaskEnqueued()` sets it back
(CTL-069). With a fake `TimeProvider`, advance at least the current interval to see the next tick.

## Connections used

- Heartbeat plane: one connection, kept across heartbeats, replaced after a failure.
- Instance-loop plane: opened and disposed within a tick, one at a time (poll and claim share one;
  the statistics refresh opens another).
- Leader plane: opened and disposed within a step, one at a time (the leader check and the reaper
  share one; each cleaner batch and each backlog count opens another). In polling mode every
  instance with an active registration opens one per tick for the leader check; in broker mode only
  when a timer of the schedule fires.

## Metrics supplied

`IMcpTasksMetrics.ObserveCleanerBacklog` is called when the hosted service is created (CTL-039). The
causes passed to `InstanceRestarted` are `drain` and `fence` (CTL-017, CTL-046).
