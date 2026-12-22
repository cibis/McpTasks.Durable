# Execution module (`execution`)

Runs claimed tools in-process: executor, the cancellation registry (the only place that stops local
work), slot accounting, held waits and answer delivery, status-message coalescing, final-move retry,
drain-deadline failing, abandoned-task settling, terminal callbacks.

## Read for a task
- Spec: `docs/specs/execution.md` (EXE-*).
- Flows: `docs/architecture/06-flows/6.4-input-and-answers.md`, `6.7-ending-and-results.md`,
  `6.8-graceful-shutdown.md` (step 3).
- Races: `docs/architecture/07-state-machine.md`.

## Contracts
- **Owns:** `Contracts/` — `ITaskExecutor`, `ICancellationRegistry`, `ISlotAccounting`,
  `ITaskToolInvoker`, `ToolOutcome`, `ITaskInput`, `ITerminalNotifier`.
- **Uses:** Storage `ITaskDialect` (move, delivery claim) and shared statements (status message,
  input request, answer); ControlPlane `IInstanceState` (self-fence deadline); Hosting terminal callback
  and enums; Telemetry names.

## Must never break
- Every write fenced by `instance_id = @me` (EXE-005).
- A held wait never takes a running slot; an answer resumes only into a free slot (EXE-010, EXE-021).
- `InputResponseReceived` raised once, after the delivery claim commits (EXE-022).
- Final move retried only until the self-fence deadline (EXE-033).

## Layout
`Contracts/` · `Executor/` · `Registry/` · `Slots/` · `Waits/` input requests and delivery ·
`Results/` status coalescing, final move, oversized-result replacement and terminal callbacks.
