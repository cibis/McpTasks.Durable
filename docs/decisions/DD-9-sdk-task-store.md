# DD-9 · Build on the SDK's `WithTasks` with our own `IMcpTaskStore`; replay claimed calls

## Decision
`WithDurableTasks` implements `IMcpTaskStore` (package `ModelContextProtocol.Extensions.Tasks`,
pinned to 2.4.0) and registers it with the SDK's `WithTasks`, adding two `tools/call` filters:

| Part | How |
|---|---|
| Receiving a call | A filter registered **before** `WithTasks` checks the client's tasks capability, runs admission, stores the call as a queued task and returns `CreateTaskResult` without calling `next`. Nothing runs on the receiving instance. |
| `tasks/get`, `tasks/update`, `tasks/cancel` | The SDK's handlers call the store. The store takes the owner from the current request, and raises an error for an unknown task on update and cancel. |
| Running a claimed task | The claiming instance sends the stored call into an in-process `McpServer` over an in-memory transport. The first filter recognises the replay and lets it through; `CreateTaskAsync` returns the claimed task's ID. |
| Stopping a tool | A filter registered **after** `WithTasks` links the cancellation-registry token to the SDK's token. |
| Outcome | For a replayed run, `SetCompletedAsync` / `SetFailedAsync` / `SetCancelledAsync` hand the outcome back to Execution, which does the fenced move. |
| Input | The tool calls `ElicitAsync` as usual. `SetInputRequestsAsync` becomes a held wait; the store raises `InputResponseReceived` only after a slot is free and the delivery claim succeeded. |
| Status messages | `notifications/progress` on the in-memory transport become status messages. |

The library does not own the whole task pipeline: an alternate filter can replace the token the
tool receives, which gives the cancellation hook the SDK's task support otherwise lacks.

## Why
The SDK then produces the wire shapes the MCP tasks specification requires, and tools ask for input
the standard way. Owning the pipeline would mean rebuilding the SDK's private input interception.

## Verified
A throwaway program over an in-memory
transport showed all of the above. It also showed:

- After the registry token is cancelled, the SDK reports the run as **completed with
  `isError: true`**. The caller must check the registry token and not treat that as a result.
- A tool that calls `ElicitAsync` without its token does not stop on cancel; answering its request
  with action `cancel` unblocks it.
- An ordinary tool exception ends as completed with `isError: true`, as the MCP specification
  requires.
- The SDK acknowledges nothing by itself for an unknown task: the store's `McpProtocolException`
  becomes the error. Its `Data` entries reach the client as error `data`.
- The first filter bypasses the SDK's capability check, so it must make its own.
- A replay is correlated by the request object, which a client cannot forge.

Step 10 also verified with SDK 2.4.0: a tool throwing a protocol error or an input-required
exception reaches `SetFailedAsync` with an error object; the `cancel` answer makes sampling and roots
calls throw; `tasks/cancel` of a finished task is acknowledged; empty `inputRequests` serialise as
`{}`; over stateless HTTP `-32021` has status 400 under revision 2026-07-28 or later (SDK 2.4.0
answers 200 to older revisions). The SDK logs every `tools/call` error, refusals
included, at error level. Tools see only `iss` and `sub`, and host filters placed before the
receiving filter run again on replay.

Not shown: stdio, stateful HTTP and a legacy-protocol client. The system tests cover HTTP.

## Consequences
The APIs used are experimental (`MCPEXP002`): the version is pinned and startup checks the filter
order. The filters depend on registration order. Users still must not call `WithTasks` themselves
(HST-002).

## Revisit when
The SDK is upgraded, or it offers public hooks for running a stored task.
