# Execution contracts

Owner: `execution`. Internal. One type per file in this folder.

| Contract | Shape (prose) | Used by | Spec |
|---|---|---|---|
| `ITaskExecutor` | `Start(ClaimedTask)` — run the tool in-process (it waits if no running slot is free); a start that throws leaves nothing behind; `TryDeliverAnswer(taskId, requestId)` — one request of a held wait is answered: deliver once all are and a running slot is free; does not block, repeat calls are safe; `CancelAndFailAllAsync(reason, cancellationToken)` — drain deadline; `TryFailAbandoned(taskId, instanceId)` — settle a task claimed by this instance that it is not running: back to the queue if its tool never started here, failed if it did and its end was not stored; does not block, false if it is running. | control-plane (start, deliver, drain, abandoned), protocol (deliver on owner) | EXE-001, EXE-021, EXE-024, EXE-034, EXE-038, EXE-039, EXE-040, EXE-041 |
| `ITerminalNotifier` | `Notify(ReapedTask, instanceId)` — run the terminal callback for a task a reaper move ended, with status failed and the entry's data: returns at once, no database call, at most 16 of these callbacks at once, the rest queued; failures logged and dropped; the drain-deadline end waits for them. | control-plane (reaper moves) | EXE-035, EXE-036 |
| `ICancellationRegistry` | `Snapshot()` of `CancellationRegistryEntry(TaskId, CreatedAt monotonic)`; `Cancel(taskId)`; `CancelAll()`; safe from any thread; cancelling does not wait for the tool; an unknown task is ignored; once `Cancel` returns, the invoker's token of that task reads as cancelled (its callbacks and linked tokens may follow later). Registration is internal to Execution. | control-plane (reconcile, fence), protocol (cancel on owner) | EXE-002…004, EXE-006 |
| `ISlotAccounting` | `RunningCount`, `WaitingCount`, `FreeRunningSlots`, `FreeWaitingSlots`, `AnswersWaitingForSlot` (tasks). | control-plane (claim gate), telemetry | EXE-010…011 |
| `ITaskToolInvoker` | `InvokeAsync(ClaimedTask, IProgress<string> status, ITaskInput input, cancellationToken)` — decrypt the request, run the tool, return a `ToolOutcome`; the tool reports status messages through `status`. Implemented outside Execution. | protocol (implement) | EXE-001, EXE-030…032 |
| `ToolOutcome` | `Payload` (bytes as stored) and `Failed`. | protocol (create) | EXE-031, EXE-032 |
| `ITaskInput` | `RequestAsync(requestId, request, cancellationToken)` — one per run, implemented by Execution: store the request, hold the wait, return the answer bytes, or null. | protocol (call) | EXE-020…027 |
| `ExecutionServiceCollectionExtensions` | `AddMcpTasksExecution()` — registers the executor, registry, slots and terminal notifier. The caller registers the storage provider and statements, instance state, metrics, tool invoker and options; a terminal callback is optional. | hosting (call), unit tests | HST-001 |

## What the invoker must do

Outcome of a run:

| The call ended as | The invoker | Task ends |
|---|---|---|
| A tool result, with or without `isError` | returns `ToolOutcome(result)` | `completed`, result stored; over the result limit, a tool result with `isError: true` made by Execution is stored instead (EXE-032) |
| A JSON-RPC error | returns `ToolOutcome(error, Failed: true)` | `failed` / `tool_error`, error object stored as result; over the result limit, no result |
| A failure of the invoker itself, or an outcome it cannot express | throws | `failed` / `tool_error`, no result |
| Anything, once the token is cancelled | returns or throws | no move from the run |

- A stored result means: tool result for `completed`, JSON-RPC error object for `failed`. A `failed`
  task can have no result (invoker failure, an oversized error object, an outcome that could not be
  stored, an abandoned task, `drained`, `input_timeout`, and every move by another module), so
  whoever answers a client builds the `error` object from the terminal reason and status message
  then.
- The invoker does not check the result limit: it returns the bytes whatever their length.
- Input: call `RequestAsync` once per request, with the SDK's request key as the ID. Bytes returned:
  raise `InputResponseReceived` with them. Null, or an exception: answer the request with action
  `cancel`. Execution never raises the event and never reads the payloads.
- A tool with several outstanding requests gets no answer until all of them are answered.
- `RequestAsync`'s own cancellation token only stops that caller waiting, also when it is cancelled
  before the request is stored: the request is stored and held all the same.

## Answer delivery

`TryDeliverAnswer` is the only thing that starts a delivery: a running slot freed later is taken at
the next call, so the caller keeps handing over every pending answered request (the instance loop
does, each tick). Calling it for a request not yet known to the executor, for example just before the
insert returns, answers false and does no harm.

## Abandoned tasks

A registry entry exists from the moment `Start` returns until the task has ended, or until its tool
has exited and Execution will write nothing more for it (EXE-002). So a task that the database shows
as claimed by this instance, and that had no entry before that read began, is not being run: pass
it to `TryFailAbandoned`. Execution remembers the tasks it started under the current registration until
their end is stored: those it fails, all others it returns to the queue (`RequeueTaskAsync`, STO-060).
Calling it from the thread that claims and starts, with the IDs of a poll,
meets its precondition.

## Using Execution in unit tests

The registered `ITaskStatements` receives `InsertInputRequestAsync`, `ReadAnswerAsync` and
`UpdateStatusAsync` and `RequeueTaskAsync`; the dialect receives `ClaimDeliveryAsync`. All use
`ConnectionPlane.Data`. The executor and the final move also take the registered `IMcpTasksTracing`.
Every timer and delay comes from the registered `TimeProvider`: `MaxInputWait` through
`CreateTimer`, the retry of a failed answer read through a delay.
