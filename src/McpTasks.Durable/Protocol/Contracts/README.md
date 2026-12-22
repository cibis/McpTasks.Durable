# Protocol contracts — the wire contract and the registration

Owner: `protocol`. Protocol is a leaf module: other modules do not call it, apart from registration.
Its contract is what **clients, the conformance suite and system tests** may rely on over MCP, plus
one internal C# type, the registration entry point.

Wire shapes are those of the MCP tasks specification of 2026-07-28 as the SDK produces them
(`ModelContextProtocol.Extensions.Tasks` 2.4.0, DD-9). Requirements: `docs/specs/protocol.md`.

## Methods

| Method | Success reply | Spec |
|---|---|---|
| `tools/call` | `CreateTaskResult`, `resultType: task`; never the tool result. The task is stored before the reply. | PRO-001, PRO-019 |
| `tasks/get` | the task: common fields plus the fields of its status | PRO-020…026 |
| `tasks/update` | empty acknowledgement; an error for an answer that does not fit its request or is too large, or more than 32 answer keys; keys that are no input request are ignored | PRO-030…034, PRO-079, PRO-081 |
| `tasks/cancel` | empty acknowledgement, not the task | PRO-040…044 |
| `subscriptions/listen` | the SDK's; it grants no task notifications (none are sent). Asking for them without declaring the extension is an error. | PRO-070 |
| `server/discover` | the SDK's: lists revision 2026-07-28 and advertises the extension in `capabilities.extensions` | PRO-062 |

Every `tools/call` becomes a task. The client must use protocol revision 2026-07-28 or later and
declare the extension `io.modelcontextprotocol/tasks` on the request (PRO-012). An empty
acknowledgement is a result with only `resultType: complete` and result metadata.

## What a `tools/call` reply guarantees

| Reply | The task |
|---|---|
| `CreateTaskResult` | is stored |
| refusal (`data.retryAfterSeconds`) | was not stored: retrying is safe |
| `-32021`, unknown tool, owner resolver error, an HTTP transport error (below) | was not stored |
| any other `-32603`, or no reply (cancelled request, lost connection) | unknown: it may be stored and run. A retry can run the tool twice. |

Once the server knows the task is stored, it replies with it even if it cannot read it back; then
`createdAt` is the instance's clock and `ttlMs` the configured TTL (PRO-019). The server waits for
that read up to `PoolWaitShedThreshold` + `DataStatementTimeout` (7 s by default), so a reply can
take that much longer under load. A later `tasks/get` reports the stored values. A reply built
without the read is normal under load: the server logs it at `Debug` only, without a stack trace. An
insert that the database committed and reported as failed is the unknown case.

## Task fields

| Field | Value |
|---|---|
| `taskId` | 32 lowercase hexadecimal characters; opaque to clients |
| `createdAt` | database time the task was created (in a creation reply possibly the instance's time, PRO-019) |
| `lastUpdatedAt` | end time of a finished task, otherwise claim time, otherwise `createdAt`; it does not advance on status messages, input requests or answers (STO-025). In the creation reply it equals `createdAt`. |
| `ttlMs` | how long after `createdAt` the task stays readable: the task's TTL, the same in every reply, except for a task ended for `ttl`, where it is larger (see Expiry). Use the latest value. |
| `pollIntervalMs` | tasks that have not ended only (PRO-010) |

## Expiry

A task is readable until `createdAt` + `ttlMs`; then it is "unknown task" (PRO-021).

- A task that passes its TTL without having ended is moved by the server's reaper, normally on its
  next run, to `failed` with `error.data.reason: ttl`. Until the move it is reported as before it
  expired.
- It then stays readable for one more TTL (less only if the server deletes it earlier, STO-013), and
  `ttlMs` grows to match: its age at the move plus that time, about twice the TTL. `tasks/update` and
  `tasks/cancel` of it are acknowledged meanwhile, as for any finished task (PRO-027).
- A task that ends in any other way keeps its TTL. If it ends after the TTL has passed and before
  the reaper moved it (its run finishes, or it is cancelled), it is unknown at once.

## Status mapping

| Internal state | MCP status | `statusMessage` | Status fields |
|---|---|---|---|
| `queued` | `working` | `Queued` | — |
| `working` | `working` | the tool's latest progress message, written at most every 15 s; may be absent | — |
| `input_required` | `input_required` | the stored message, may be absent; `Answer received, resuming shortly` while all requests are answered and the task waits for a slot | `inputRequests` |
| finished `completed` | `completed` | the stored message, may be absent | `result` |
| finished `failed` | `failed` | always present: the stored message; where none was stored (such as a move by the reaper), the fixed text of the terminal reason (STO-051) | `error` |
| finished `cancelled` | `cancelled` | the stored message, may be absent | — |

- `inputRequests`: every unanswered request, keyed by an ID of the same form as `taskId`. It can be
  empty (`{}`) while a task whose requests are all answered has not resumed yet. A key is not reused.
- `result`: the tool result. A result with `isError: true`, which includes an ordinary tool
  exception, is `completed`. So is a cancellation exception the tool raises itself, such as its own
  timeout, while the task is not being cancelled: it does not make the task `cancelled` or `failed`
  (PRO-052). A tool result over the result limit (`MaxResultBytes`) is not stored: it is replaced by
  a tool error result (`isError: true`) that names the limit and asks for a link, and the task is
  `completed`, also when the tool's own result had `isError: true` (EXE-032). The text of that result
  is not part of the contract.
- `error`: a JSON-RPC error object. It is the run's own error when the call ended in one and the
  error object is within the result limit. Otherwise the server builds it: `code` `-32603`, `message`
  the status message, `data.reason` one of `tool_error`, `instance_dead`, `drained`, `fenced`,
  `ttl`, `input_timeout`. A run's own error need not carry `data.reason`, and its `message` may
  differ from the task's `statusMessage`.

## Answers and cancel

- `inputRequests` holds only requests the client declared support for on the `tools/call` that
  created the task (PRO-058): `elicitation` with the mode (`form`; an empty object means `form` only;
  `url`), `sampling` (with `sampling.tools` for a request with tools) and `roots`. A client that
  declares none of them gets no input request; what the tool does instead is the tool's choice, and
  one that does not handle it ends `completed` with `isError: true`.
- The first answer to a request wins. A repeat, a different second answer, an unknown key and an
  answer to a finished task are ignored and acknowledged, whatever they contain.
- An answer to an outstanding request must fit it (PRO-034): an elicitation result with a known
  `action` and, for an accepted form, `content` that keeps the `requestedSchema` (except `format`);
  a sampling result; or a roots result. If any answer of a call does not fit, the call fails with
  `-32602`, nothing of it is stored, and the questions stay open: send the corrected answers again.
  A client that cannot or will not answer an elicitation sends `{"action":"decline"}` or
  `{"action":"cancel"}`. For sampling and roots MCP defines no such answer: cancel the task, or leave
  it to the input timeout.
- An acknowledged answer is not yet delivered: the task stays `input_required` until every
  outstanding request is answered and a running slot is free.
- Cancel ends the task at once. Cancelling a finished task changes nothing and is acknowledged. The
  tool stops cooperatively, possibly after the reply.

## Broker mode

With a signal broker registered (HST-046; optional with PostgreSQL and SQL Server, DD-14) the server tells the instance running a task directly, instead of that instance
finding out on its next poll (PRO-072…075). Replies are as above, except:

- `tasks/cancel` of a task running on another instance, and `tasks/update` with an answer for one,
  can fail with the retryable error `signal_failed` (below) when that instance could not be told
  within 5 s. The cancel or the answer is then already stored. **Repeat the call**: it changes
  nothing again and tells the instance again. This includes cancelling a task that is already
  `cancelled`.
- If the call is not repeated, a cancelled tool may run to its end (the task stays `cancelled`, its
  result is discarded), and an answered task may end `failed` with `input_timeout`. The same can
  happen if the server crashes between storing and telling, or the client gives up on the request
  then.
- `tools/call` is unchanged: a queued task is announced to the fleet without delaying the reply.

## Errors

| Case | Code | `data` | Spec |
|---|---|---|---|
| Task missing, expired or another owner's (`get`, `update`, `cancel`), or a task ID of another form | `-32602`, message `Unknown task: '<the ID sent>'` | none | PRO-021 |
| Unknown tool | `-32602` | — | PRO-013 |
| Client did not declare the tasks extension, or uses an older protocol revision (HTTP status below) | `-32021` | `requiredCapabilities` naming the extension | PRO-012 |
| `subscriptions/listen` with `notifications.taskIds` (not empty) from a client that does not declare the extension (HTTP 400) | `-32021` | `requiredCapabilities` naming the extension | PRO-070 |
| `tasks/get`, `update`, `cancel` without the extension (HTTP 400 under 2026-07-28 or later); nothing changes | `-32021` | `requiredCapabilities` naming the extension | PRO-063 |
| HTTP: `_meta` names revision 2026-07-28 or later and `MCP-Protocol-Version` is absent or names an older one (400) | `-32020` | none | PRO-061 |
| HTTP, under 2026-07-28 or later: `Mcp-Method` missing or differing; `Mcp-Name` missing or differing from the tool name (`tools/call`) or the task ID (`tasks/*`); the version header differing from `_meta` (400) | `-32020` | none | PRO-064 |
| HTTP, under 2026-07-28 or later: no `_meta`, or no protocol version or client capabilities in it (400) | `-32602` | none | PRO-065 |
| HTTP: `MCP-Protocol-Version` names a revision the server does not implement (400) | `-32022` | `supported`, `requested` | PRO-066 |
| HTTP, under 2026-07-28 or later: unknown method (404) | `-32601` | none | PRO-067 |
| `tasks/update` with an answer that does not fit its outstanding request. Message `Invalid answer to input request '<key>': <fault>`; the fault text is not part of the contract. | `-32602` | none | PRO-034 |
| No owner: the default owner resolver refuses a request without issuer or subject (`tools/call`, `get`, `update`, `cancel`). Not retryable. | `-32600`, message naming `IMcpTaskOwnerResolver` | none | PRO-015, HST-038 |
| Owner whose issuer or subject is longer than 400 characters, after the resolver (all four methods). Not retryable. | `-32600`, fixed message | none | PRO-083 |
| `tools/call` whose `params` exceed `MaxArgumentsBytes`; no task is created | `-32602`, message names `MaxArgumentsBytes` | none | PRO-080 |
| `tasks/update` with an answer to an outstanding request larger than `MaxAnswerBytes`; nothing is written | `-32602`, message names `MaxAnswerBytes` | none | PRO-081 |
| `tasks/update` with more than 32 answer keys; nothing is read or written | `-32602`, message names the limit | none | PRO-079 |
| HTTP: a body the library must buffer (PRO-061) larger than the larger of `MaxArgumentsBytes` and `MaxAnswerBytes` plus 64 KiB (413) | no JSON-RPC message | none | PRO-082 |
| `tasks/update`, `tasks/cancel` above the owner's shared write rate: refusal with reason `rate_limited` (as `tasks/get`, own bucket) | `-32603` | `reason`, `retryAfterSeconds` | PRO-078 |
| Any other MCP protocol error of a custom owner resolver | as thrown | as thrown | PRO-015 |
| Any other server failure | `-32603` | none | PRO-015 |
| Refusal (retryable) | `-32603` | `reason`, `retryAfterSeconds` | PRO-006 |
| Broker mode: the cancel or answer is stored, but the instance running the task was not told (`cancel`, `update`; retryable) | `-32603`, message `The instance running the task could not be told. Retry the request.` | `reason: signal_failed`, `retryAfterSeconds: 5` | PRO-075 |

Over HTTP, `-32021` has status 400 for a request under protocol revision 2026-07-28 or later, as the
MCP specification requires. For a request under an older revision, which does not define this error,
the library sets no status: the SDK's transport decides it (200 with SDK 2.4.0), and clients must not
rely on it.

No other code from `-32099` to `-32020` is used (PRO-068). The messages of the transport errors are
not part of the contract.

A client recognises a refusal by `data.retryAfterSeconds`, not by the code or message.

| `reason` | Method | When | `retryAfterSeconds` |
|---|---|---|---|
| `owner_queue_full` | `tools/call` | the owner has `MaxQueuedPerOwner` queued tasks | admission formula |
| `queue_wait` | `tools/call` | estimated wait above `AdmissionMaxWait` | admission formula |
| `queue_full` | `tools/call` | `MaxQueuedTasks` queued in the fleet | admission formula |
| `shed` | `tools/call` | the instance waits too long for a database connection | admission formula |
| `fenced` | `tools/call` | the instance is fenced | admission formula |
| `rate_limited` | `tasks/get`, `tasks/update`, `tasks/cancel` | the owner exceeds the rate on this instance (`tasks/update` and `tasks/cancel` share one bucket, `tasks/get` has its own) | until a token is free, at least 1 |
| `signal_failed` | `tasks/cancel`, `tasks/update` | broker mode only: stored, but the instance running the task was not told; not counted in `mcptasks.calls.rejected` | 5 |

Admission formula: estimated wait in seconds ÷ 10, rounded up, clamped to 5–60; 5 while the estimate
is unknown. Clients should retry with backoff and jitter and honour the hint. No refusal creates a
task.

## Refusals in the server log

A refusal is normal under load and is counted in `mcptasks.calls.rejected`. The SDK (2.4.0)
nevertheless logs each one, with a stack trace, in the category
`ModelContextProtocol.Server.McpServer`; the library cannot prevent this without changing the reply
or what the host's `tools/call` filters see.

| Level | Event ID, name | Written for | Exception message |
|---|---|---|---|
| Error | 1433779783, `ToolCallError` (`"<tool>" threw an unhandled exception.`) | a refused `tools/call` | `The server cannot accept the call now. Retry later.` |
| Warning | 975074943, `LogRequestHandlerException` (`... request handler failed ...`) | a refused `tools/call` | the same |
| Warning | 975074943, `LogRequestHandlerException` | a refused `tasks/get` (`rate_limited`) | `Too many tasks/get requests. Retry later.` |

To drop them, filter on all of: the category, the event ID, the exception type
`ModelContextProtocol.McpProtocolException` and one of these two messages. This needs a log pipeline
or provider that can filter on the exception. Do not raise the level of the whole category: the same
events report a tool that really failed and every other failed request. The two messages are part of
this contract; the event IDs and names are the SDK's and may change with its version.

## Origin (HTTP)

The endpoints of the SDK's `MapMcp` answer `403 Forbidden`, with no body, to a request with an
`Origin` header that is not an allowed origin (PRO-060). No origin is allowed by default, so a client
running in a browser needs its origin allowed. A request without the header, as a client outside a
browser sends it, passes. The host's other endpoints are not checked. Allowing an origin does not
configure CORS: a browser client on another origin also needs the host's CORS policy on the endpoint.

The allowed values are `OriginCheckOptions.AllowedOrigins` (see Registration). Each is the header as a
browser sends it, `scheme://host` with `:port` unless it is the scheme's default, compared as a whole,
ignoring case.

## Protocol version header (HTTP)

A request under revision 2026-07-28 or later must send `MCP-Protocol-Version` with the revision its
`_meta` names; otherwise it is refused before anything is run or stored (PRO-061, PRO-064). Clients of
earlier revisions are not affected: their requests name no such revision in `_meta`, with or without
the header. The server does not tell a modern request without the header apart from them by guessing
a revision: its `_meta` decides.

## pollInterval

See PRO-010, PRO-017 and PRO-018. Clients must honour it; the per-owner rate limit (PRO-011) enforces it.
Each reply carries the interval to wait before the next poll: use the latest one, do not keep an
earlier one.

| Task | `pollIntervalMs` with the default options |
|---|---|
| queued | around A = estimated wait ÷ 4, kept within 5–30 s; never outside 5–30 s |
| queued, wait unknown | A = queued tasks in the fleet ÷ 200 seconds, kept within 5–30 s: 5 s up to 1 000 queued, 30 s from 6 000; 5 s while the server has no queue statistics yet |
| queued, A below 30 s | random in each reply, from 0.8 × A to 1.2 × A within 5–30 s; so 5–6 s at A = 5 s |
| queued, A = 30 s | 24–30 s, chosen from the task ID and the time of the reply so that the next polls of different tasks spread over a 27 s cycle (rule in PRO-017) |
| running | 1 s, 2 s from 10 s of running, 5 s after 60 s |
| waiting for input | 5 s |

A queued task's interval therefore differs between tasks and from reply to reply, also while the
estimate does not change. Clients that start together drift apart over a few polls: at A = 30 s about
three to four, during which their reads still come in waves.

## What a tool sees

A tool runs later, possibly on another instance, from the stored call (PRO-050…055), in an
in-process server built from the application's root MCP server options. Its user is authenticated and
has only the claims `iss` and `sub` of the task's owner, as the owner resolver returned them. There
is no HTTP request. The call's progress token is replaced. Filters the host registered run again for
this run; one before the library's receiving filter runs both when the call is received and when it
is replayed. A tool asks for input with `ElicitAsync` (or sampling, roots) and should pass its
`CancellationToken`: without it, a cancelled task ends the wait only through the `cancel` answer the
library gives (PRO-054), which a sampling or roots call receives as an exception. The server's
`ClientCapabilities` are those the client declared on the call; asking for input it did not declare
throws `InvalidOperationException`, as outside a task (PRO-058). Progress messages become the task's
status message.

## Registration

| Contract | Shape (prose) | Used by | Spec |
|---|---|---|---|
| `ProtocolServerBuilderExtensions` | `AddMcpTasksProtocol(this IMcpServerBuilder)`: the library's receiving filter, the SDK's `WithTasks` with the library's `IMcpTaskStore`, the library's cancellation filter; the message filter of `subscriptions/listen` (PRO-070); the startup check of their order and of a second `WithTasks` (PRO-014); `ITaskToolInvoker` and `ITaskToolCatalog`; the `Origin` check of the MCP endpoint (an ASP.NET Core matcher policy, PRO-060); the `MCP-Protocol-Version` check of the MCP endpoint (a second matcher policy, PRO-061); no Data Protection services (the optional request protector is the host's, DD-12). Calling again changes nothing. | hosting (call), unit tests | HST-001, PRO-060, PRO-061 |
| `OriginCheckOptions` | options class, resolved through `IOptions`: `IList<string> AllowedOrigins`, empty by default. The caller adds to it to allow origins; Protocol validates nothing. | hosting (fill from its options), unit tests | PRO-060 |

The caller registers:

- the storage provider, `AddMcpTasksStorage()`, `AddMcpTasksExecution()`, `AddMcpTasksTelemetry()`;
- `IInstanceState` and `IAdmissionStatisticsSource` (`AddMcpTasksControlPlane()`);
- optionally `ISignalPublisher` (`AddMcpTasksControlPlane()` registers it; without one, or while it is
  disabled, Protocol sends nothing, PRO-072…076, but still calls `TaskEnqueued()` on a disabled one,
  PRO-076);
- `IMcpTaskOwnerResolver` and, optionally, `IMcpTaskTerminalCallback`;
- `DurableTasksOptions`, with `AdmissionMaxWait` and `FinishedRetention` set (Hosting's defaults do
  that);
- optionally a `TimeProvider`, an `ITaskToolInvoker` or an `ITaskToolCatalog` before the call;
- optionally the allowed origins, by configuring `OriginCheckOptions`.

The user must not call `WithTasks` as well (HST-002).

The startup check is a hosted service that fails in `StartingAsync`. The store serves only requests
that come through the MCP server: it cannot be called on its own.

## Using Protocol in unit tests

Register fakes, then drive an `McpServer` built from the resolved `McpServerOptions`, or call the
invoker with a `ClaimedTask` whose request a received call stored. Admission calls
`ITaskStatements.CountQueuedTasksAsync`, the dialect's `EnqueueAsync` and then `ITaskReader`;
`tasks/update` calls `ITaskReader`, `ITaskStatements.ReadOutstandingInputRequestsAsync` (the
requests answers are checked against, PRO-034), `WriteAnswerAsync` and
`ITaskExecutor.TryDeliverAnswer`; `tasks/cancel` calls
`MoveAsync`, then, if the move was won, `ICancellationRegistry.Cancel` (PRO-044) and, for a
registered callback, `ReadEndedTaskAsync`. With any `ISignalPublisher`, admission calls
`TaskEnqueued()` after the enqueue. With an enabled one: admission then calls
`AnnounceWorkAsync` in the background and, after `ITaskReader` returned the task still active,
`SendToLeaderAsync(TaskQueued)` in the background with the read row's `ExpiresAt` (none when the
read-back found no active task); `tasks/cancel` calls the dialect's `ReadAsync` after a won move
of a task that was queued, then `NotifyAsync`; `tasks/update` calls `NotifyAsync` after the writes;
a `NotifyAsync` is skipped when the task's instance is `IInstanceState.InstanceId`.
All database calls use `ConnectionPlane.Data`.
The rate limit and the shed threshold use the registered `TimeProvider`.
