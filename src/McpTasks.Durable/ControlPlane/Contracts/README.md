# ControlPlane contracts

Owner: `control-plane`. Internal. One type per file in this folder.

| Contract | Shape (prose) | Used by | Spec |
|---|---|---|---|
| `IInstanceState` | Current `InstanceId`; `IsActive`, `IsFenced`, `IsDraining`, `IsLeader`; monotonic `LastHeartbeatStart` (start of the last successful heartbeat), `HeartbeatThreadLastTick`, `DatabaseLastReachable`, `SelfFenceDeadline`; `FenceToken`, cancelled on fence, one per registration. `IsActive` turns false once the drain has marked the row. Never blocks. | hosting (health), protocol (refuse when fenced), execution (final-move retry deadline) | CTL-010…016, CTL-030, CTL-042 |
| `IAdmissionStatisticsSource` | `TryGetLatest(out QueueStatistics, out age)`: latest statistics (Storage vocabulary) with their age; false before the first refresh. Never blocks. | protocol, telemetry (gauges) | CTL-028 |
| `IDrainControl` | `BeginDrain()` for preStop, repeat calls ignored; monotonic `DrainDeadline`; `Completion` completes when the instance row is marked dead, or there is none to mark. | hosting | CTL-040…045 |
| `ITaskToolCatalog` | `ToolNames`: the tools this instance can run; in memory, never blocks; while empty nothing is claimed. Implemented outside ControlPlane. | protocol (implement) | CTL-024 |
| `ControlPlaneServiceCollectionExtensions` | `AddMcpTasksControlPlane()`: registers instance state, admission statistics, drain control and the hosted service running the control-plane threads. | hosting (call), unit tests | HST-001 |

## Registration

The caller of `AddMcpTasksControlPlane()` also registers `ITaskStorageProvider`, Storage's
`IControlStatements` (`AddMcpTasksStorage`; register a fake before that call), Execution
(`AddMcpTasksExecution`), `IMcpTasksMetrics`, `ITaskToolCatalog`, the options and optionally a
`TimeProvider` (before the call).

`StartAsync` starts five threads and returns at once: the heartbeat watchdog, the heartbeat
statements, the instance loop, the leader and the drain. `IInstanceState.IsActive` turns true when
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

## Connections used

- Heartbeat plane: one connection, kept across heartbeats, replaced after a failure.
- Instance-loop plane: opened and disposed within a tick, one at a time (poll and claim share one;
  the statistics refresh opens another).
- Leader plane: opened and disposed within a step, one at a time (the leader check and the reaper
  share one; each cleaner batch and each backlog count opens another). Every instance with an active
  registration opens one per tick for the leader check.

## Metrics supplied

`IMcpTasksMetrics.ObserveCleanerBacklog` is called when the hosted service is created (CTL-039). The
causes passed to `InstanceRestarted` are `drain` and `fence` (CTL-017, CTL-046).
