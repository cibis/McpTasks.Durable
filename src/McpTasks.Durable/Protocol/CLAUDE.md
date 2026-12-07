# Protocol module (`protocol`)

The MCP-facing data plane: the `tools/call` filter (admission → enqueue → `CreateTaskResult`), and
the `tasks/get`, `tasks/update`, `tasks/cancel` handlers; `pollInterval`, per-owner rate limit,
shedding, refusals. Built on public SDK APIs only.

## Read for a task
- Spec: `docs/specs/protocol.md` (PRO-*).
- Flows: `docs/architecture/06-flows/6.1-admission.md`, `6.2-creation-and-polling.md`,
  `6.4-input-and-answers.md` (steps 1–2), `6.5-cancel.md`.
- Races with cancel/answer: `docs/architecture/07-state-machine.md`.
- SDK and SEP-2663 assumptions: `docs/architecture/15-open-questions.md` Q3, Q4.

## Contracts
- **Owns:** the wire contract — `Contracts/README.md` (status mapping, error data, reasons).
- **Uses:** Hosting public types and options; Storage `ITaskDialect` (enqueue, answer write, move),
  `ITaskReader`; ControlPlane `IAdmissionStatisticsSource`, `IInstanceState`; Execution
  `ITaskExecutor.TryDeliverAnswer`; Telemetry names.

## Must never break
- Admission uses cached statistics + one indexed count only (PRO-005).
- A refusal never creates a task row (PRO-006).
- Another owner's task is indistinguishable from a missing one (PRO-021).

## Layout
`Contracts/` · `Pipeline/` filters, task store, startup check, tool catalog · `Admission/` ·
`Handlers/` get, update, cancel · `Polling/` pollInterval and rate limit · `Replay/` running a claimed
task.
