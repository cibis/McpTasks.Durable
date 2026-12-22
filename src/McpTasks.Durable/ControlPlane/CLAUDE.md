# ControlPlane module (`control-plane`)

The correctness core. Runs on its own threads and connections (DD-8): heartbeat + self-fence
watchdog, the 500 ms instance loop (polling mode) or the broker coordinator (broker mode), leader
duties (reaper, cleaner), the drain sequence. Work on one sub-folder per session where possible.

In broker mode an idle instance (no task of its own, nothing queued) runs no instance loop and no
periodic poll: its control-plane statements are the heartbeat (every 5 s), one poll per registration,
and a claim only after a wake-up (or after a full claim or a broker recovery). Statistics are
read on demand only. The leader adds its timers and a wake-up read every 10 s. Database health
sampling is not part of this module.

## Read for a task (pick the sub-folder's line)
- Spec: `docs/specs/control-plane.md` (CTL-*), sections match the sub-folders.
- `Heartbeat/` → `docs/architecture/06-flows/6.6-heartbeat-fence-reaper.md` (heartbeat, watchdog),
  `08-failure-modes.md` F1, F2, L1.
- `InstanceLoop/` → `06-flows/6.3-instance-loop.md`, `6.1-admission.md` (statistics), F4, L6.
- `Leader/` → `06-flows/6.6-heartbeat-fence-reaper.md` (leader, reaper, cleaner), F4, L7.
- `Drain/` → `06-flows/6.8-graceful-shutdown.md`, DD-1.
- Timer relationships: `docs/architecture/10-timing-and-defaults.md`.

## Contracts
- **Owns:** `Contracts/` — `IInstanceState`, `IAdmissionStatisticsSource`, `IDrainControl`,
  `ITaskToolCatalog`, `ISignalPublisher`, `AddMcpTasksControlPlane`.
- **Uses:** Storage `ITaskDialect` (heartbeat, claim, poll, statistics, reaper steps),
  `IControlStatements` (registration, leader check, cleaner, scheduled-leader reads) and connection
  planes; Hosting `IMcpTaskSignalBroker` (broker mode); Execution `ITaskExecutor`, `ICancellationRegistry`, `ISlotAccounting`;
  Telemetry names.

## Must never break
- Self-fence (75 s) < lease (90 s), measured from the **start** of the last successful heartbeat (CTL-013).
- Overload never delays the heartbeat: dedicated thread and non-pooled connection (CTL-001, CTL-003).
- The claim holds a share lock on the instance's own active row (CTL-025).
- The reaper acts only with its own fresh heartbeat and 10 s after its own reconnect (CTL-031).
- Reconcile only registry entries created before the poll started (CTL-021).

## Layout
`Contracts/` · `Heartbeat/` · `InstanceLoop/` (polling loop, shared steps, `IWorkCoordinator`) ·
`Leader/` (5 s cycle of polling mode; `LeaderWorker.Scheduled.cs` = scheduled leader of broker
mode, CTL-059…066, DD-15) · `Drain/` · `Broker/` (broker coordinator, signal publisher;
CTL-051…055, CTL-067, CTL-068, CTL-071; DD-14). Polling idle back-off: CTL-069 (DD-15).
