# Protocol — spec (PRO)

The MCP-facing data plane: `tools/call` filter, admission, `tasks/get`, `tasks/update`,
`tasks/cancel`, `pollInterval`, rate limit, shedding, and running a claimed task (DD-9). Code:
`src/McpTasks.Durable/Protocol/`. Wire contract: `Protocol/Contracts/README.md`.

The wire shapes are those of the SDK's task support and the MCP tasks specification of 2026-07-28.
"Not found" is the error of PRO-021; a **refusal** is the error of PRO-006.

## tools/call and admission

Checks run in this order: PRO-012, PRO-013, PRO-008, the owner resolver (HST-030), then admission
(PRO-003, with PRO-007). Over HTTP the transport checks come before all of them (PRO-061, PRO-064…066).

**What a reply guarantees** (PRO-019). A `CreateTaskResult`: the task is stored. A refusal
(PRO-006): no task was stored. Any other error, or no reply at all (cancelled request, lost
connection): nothing about the task. The database can commit an insert and still have it reported as
failed, for example when the connection is lost or the statement times out. The call is then answered
with `-32603`, the task may still run, and the client never learns its ID, so a retry can run the
tool twice. The library does not detect this: MCP has no idempotency key. A tool with effects that
must not happen twice has to guard them itself.

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-001 | An admitted `tools/call` MUST store one `queued` task (`instance_id` NULL, owner, tool name and version, encrypted request, `TaskTtl`) before it replies, without running the tool, and return a `CreateTaskResult` (`resultType: task`) with `taskId` (32 lowercase hexadecimal characters), `status: working`, `statusMessage: Queued`, `createdAt`, `lastUpdatedAt` (equal to `createdAt`), `ttlMs` and `pollIntervalMs` (PRO-010, queued). `createdAt` and `ttlMs` MUST be the stored task's, as `tasks/get` reports them until the task has ended (afterwards `ttlMs` differs only as in PRO-027), except where PRO-019 says otherwise. | §6.2, DD-9 | unit, conformance |
| PRO-002 | A queued task MUST be reported as `working` with status message `Queued`. | §6.2 | conformance |
| PRO-003 | Admission MUST check, in order: (1) per-owner queued count ≥ `MaxQueuedPerOwner` (100) → refuse `owner_queue_full`; (2) estimated wait > `AdmissionMaxWait` → refuse `queue_wait`; (3) fleet depth ≥ `MaxQueuedTasks` (10 000) → refuse `queue_full`; (4) otherwise insert. | §6.1 | unit, CH-11 |
| PRO-004 | Estimated wait = queue depth ÷ drain rate, from the cached admission statistics (ControlPlane). It is **unknown** while there are no statistics yet, while fewer than `AdmissionMinClaims` (10) claims were made in the 15-min window, or while none was made. Check (2) MUST be skipped while it is unknown, and check (3) while there are no statistics. | §6.1 | unit |
| PRO-005 | Admission MUST use only the cached statistics (refreshed every 5 s, CTL-028; used whatever their age) plus one indexed count of the owner's queued tasks; no other query decides admission. | §6.1, §9.2 | unit |
| PRO-006 | A refusal MUST be a retryable JSON-RPC error with code `-32603` whose `data` carries `reason` (string) and `retryAfterSeconds` (integer). Except for `rate_limited` (PRO-011), `retryAfterSeconds` = estimated wait in seconds ÷ 10, rounded up and clamped to 5–60, and 5 while the estimate is unknown. A refused call MUST create no task row. Every refusal MUST be counted once in `mcptasks.calls.rejected` with its reason. | §6.1, §12, DD-9 | unit, CH-11 |
| PRO-007 | A new call that waits longer than `PoolWaitShedThreshold` (2 s) for a main pool connection during admission MUST be refused with reason `shed`, whether or not the driver stops waiting; a connection that arrives later is closed. The wait of each call, given up or not, MUST be recorded in `mcptasks.pool.wait` with pool `main`. | L1, §10, §12 | unit, LT-L2 |
| PRO-008 | While the instance is fenced it MUST refuse new calls with reason `fenced`, without a database query. | §12 | unit, CH-04 |
| PRO-009 | The stored request MUST hold the call (tool name, arguments and request metadata) and the owner's issuer and subject, as JSON. When an `IMcpTaskRequestProtector` is in use (HST-040) the JSON MUST be protected with it, so that any instance of the deployment can unprotect it, and the stored tool version MUST be `1` (protected request). Without one the request MUST be stored as plain UTF-8 JSON with tool version `2`, and nothing in the module needs Data Protection services. | §5, §11.3, DD-9, DD-12 | unit |
| PRO-012 | A `tools/call` from a client that does not declare the extension `io.modelcontextprotocol/tasks` on the request MUST fail with `-32021`, naming the extension in `data.requiredCapabilities`. A request under a protocol revision before 2026-07-28 counts as not declaring it. No task is created and the tool does not run. Over HTTP the status MUST be 400 for a request under 2026-07-28 or later; for an older revision the SDK's transport decides it. | DD-9 | unit, conformance |
| PRO-013 | A `tools/call` naming a tool this instance does not have (PRO-057) MUST fail with `-32602` and create no task. | DD-9, §6.3 | unit, conformance |
| PRO-014 | Startup MUST fail unless the alternate-result `tools/call` filters include, adjacent and in this order, the library's receiving filter, the SDK's task filter and the library's cancellation filter. It MUST also fail, with a message naming `WithTasks` and `WithDurableTasks`, when there is more than one task filter of the SDK (HST-002). | DD-9, §11.4 | unit |
| PRO-015 | A `tools/call` the server cannot accept MUST be answered with a JSON-RPC error, never with a tool result. An MCP protocol error, including one from the owner resolver, MUST reach the client unchanged; any other failure MUST be `-32603` with a fixed message and no exception details. On `tasks/get`, `tasks/update` and `tasks/cancel` an exception of the owner resolver MUST reach the client as the request's error the same way. An owner resolver failure MUST NOT read, write or create anything, and is neither "not found" nor a refusal. | HST-030, HST-038 | unit, conformance |
| PRO-016 | The instance MUST supply the gauge `mcptasks.admission.estimated_wait` with the estimate of PRO-004 from startup, with no value while it is unknown. | §12 | unit |
| PRO-019 | Once the insert of PRO-001 has succeeded, a call whose request is not cancelled MUST be answered with its `CreateTaskResult`. A failure to release the insert's connection MUST NOT fail it. The instance MUST wait for the read-back of the task (STO-025) up to `PoolWaitShedThreshold` + `DataStatementTimeout` (2 s + 5 s = 7 s), the time a read may wait for its connection and then run its statement, and no longer; this wait is not shed (PRO-007). If the read fails, finds nothing or does not end in that time, `createdAt` and `lastUpdatedAt` MUST be the instance's clock (`TimeProvider`) after the insert and `ttlMs` MUST be `TaskTtl`. This is expected under load: it MUST NOT be logged above `Debug`, a `Debug` entry names the task and the cause, and no entry about the read-back carries an exception or stack trace. Later `tasks/get` replies report the stored values, so `createdAt` may differ from this reply by the difference between the clocks. | §6.2 | unit |

## Polling and rate limit

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-010 | `pollIntervalMs` MUST be given for a task that has not ended and omitted for a finished one: queued → the advised interval, estimated wait ÷ 4 clamped to `QueuedPollIntervalMin`–`QueuedPollIntervalMax` (5–30 s), or while the estimate is unknown as in PRO-018, spread as in PRO-017; running < 10 s → `ShortRunPollInterval` (1 s); running 10–60 s → `MediumRunPollInterval` (2 s); running > 60 s → `LongRunPollInterval` (5 s); waiting for input → `WaitingPollInterval` (5 s). Running time is the time since the claim, measured on the database clock (STO-016). | §6.2 | unit |
| PRO-017 | The `pollIntervalMs` of a queued task, in the creation reply and in `tasks/get`, MUST be spread around the advised interval A of PRO-010, so that clients that start together drift apart. It lies from L = the larger of 0.8 × A and `QueuedPollIntervalMin` to H = the smaller of 1.2 × A and `QueuedPollIntervalMax`: only upwards at the minimum, only downwards at the maximum (24–30 s by default). **Below the maximum** it MUST be drawn uniformly at random from L–H for each reply. **At the maximum** it MUST aim the next poll at the task's slot in a cycle C = (L + H) ÷ 2 (27 s): slot s = (the number in the last 8 hexadecimal characters of `taskId` ÷ 2³²) × C; d = the smallest time ≥ 0 for which (Unix time of the reply + L + d) mod C = s; the interval is L + d if that is at most H, otherwise H if L + d − H < C − d, else L. The time is the instance's clock (`TimeProvider`), not database time. If H ≤ L, the interval is A. Milliseconds are truncated. | §6.2, §9 | unit, LT-L3 |
| PRO-018 | While the estimate is unknown (PRO-004), the advised interval A of a queued task MUST be queue depth ÷ 200 seconds, clamped to `QueuedPollIntervalMin`–`QueuedPollIntervalMax`: a target of 200 queued-task reads per second over the fleet, fixed and not an option (with the defaults 5 s up to 1 000 queued tasks, 30 s from 6 000). The depth is that of the cached admission statistics (PRO-005); while there are none, A is the minimum. A is then spread as in PRO-017, also at the maximum. The estimate stays unknown for PRO-003, PRO-006 and PRO-016. | §6.2, §9 | unit, LT-L3 |
| PRO-011 | `tasks/get` MUST be limited per owner per instance by a token bucket of `GetRateLimitPerSecond` (5/s) with burst `GetRateLimitBurst` (20). A call above it MUST be refused with reason `rate_limited` and `retryAfterSeconds` = the time until a token is available, rounded up, at least 1, without reading the task. | §6.2 | unit, LT-L3 |

## tasks/get

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-020 | `tasks/get` MUST read through the Storage read contract (active first, then finished, owner-filtered). | §5.3 | unit |
| PRO-021 | A task that does not exist, has passed `result_expires_at`, or belongs to another owner MUST give the same "not found" error on `tasks/get`, `tasks/update` and `tasks/cancel`: code `-32602`, with nothing in it that tells these cases apart. A task ID not in the form of PRO-001 is a task that does not exist. | §5.3, DD-9 | conformance |
| PRO-022 | A task that ends between the two reads MUST NOT produce a false "not found". | §5.3 | conformance, CH-13 |
| PRO-023 | `tasks/get` MUST report `status` and `statusMessage` as in the wire contract's status mapping (a `failed` task always has a message, STO-051), with `taskId`, and `createdAt`, `lastUpdatedAt` and `ttlMs` as read (STO-025). | §6.2, DD-9 | unit, conformance |
| PRO-024 | An `input_required` task MUST be reported with `inputRequests` holding every outstanding request as read (STO-024), keyed by the request ID in the form of PRO-001, which is the key the client answers with. It is empty when none is outstanding. | §6.4, DD-9 | unit, conformance |
| PRO-025 | A `completed` task MUST carry the stored tool result as `result`, including one with `isError: true`. | §7, DD-9 | conformance |
| PRO-026 | A `failed` task MUST carry a JSON-RPC `error` object. With a stored result, that object is returned unchanged. Without one it MUST be built: code `-32603`; `message` = the status message as read (the stored one, or the fixed text of the terminal reason, STO-051), or a fixed text naming the reason if the read gives none; `data.reason` = the `terminal_reason`. It MUST NOT carry exception details. | §7, DD-9 | unit, conformance |
| PRO-027 | A task the reaper ends for `ttl` (STO-013) MUST be reported by `tasks/get` as `failed` with the built error of PRO-026 (`data.reason: ttl`) until its `result_expires_at`, one more TTL after the move or earlier (STO-013). Its `ttlMs` is as read (STO-025): it reaches to then, so it is larger than in the creation reply. While it is readable, `tasks/update` and `tasks/cancel` of it are acknowledged as for any finished task (PRO-032, PRO-041); afterwards PRO-021 applies. Until the move the task is reported as before it expired. | STO-013 | conformance |

## tasks/update (answers)

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-030 | `tasks/update` on any instance MUST write an answer only if the input request has no answer yet and its task is still active and owned by the caller. The first answer wins. For a task the caller can read (PRO-021) the reply is an empty acknowledgement, whether or not anything was written, unless PRO-034 rejects the call. | §6.4, DD-9 | conformance |
| PRO-031 | An identical repeated answer MUST be acknowledged and change nothing. | §6.4 | conformance |
| PRO-032 | A different answer to an already answered request, an answer under a key that is no input request of the task, and any answer to a finished task MUST be ignored and acknowledged. The other answers of the same call are still written. Ignored answers are not checked (PRO-034). | §6.4, DD-9 | conformance |
| PRO-033 | For each answer of the call whose request is then answered (written now or before), the instance MUST hand it to Execution for immediate delivery. Execution does nothing unless this instance holds the wait, and decides whether a slot is free; otherwise the owner's next loop tick delivers it. | §6.4, EXE-021 | unit, CH-02 |
| PRO-034 | Before writing any answer of a call, every answer to an outstanding request (unanswered, of an active task of the caller) MUST be checked against that request. If one does not fit, the call MUST fail with `-32602` and a message that names its key and the fault but repeats no value the client sent; nothing of the call is written or delivered, and every question stays open. An answer **fits** when it is a JSON object (not `null`) and: **elicitation**: `action` is `accept`, `decline` or `cancel`; `content`, if present and not `null`, is an object. For `accept` of a form request (any `mode` but `url`) with a `requestedSchema`: `content` has every `required` property; each of its values is a string, number, boolean or array of strings; and each value of a property in the schema has the property's `type` (an `integer` is any number without a fraction) and keeps its `minimum`, `maximum`, `minLength`, `maxLength` (in code points), `minItems`, `maxItems`, `enum`, `oneOf` and, for array items, `items.enum` or `items.anyOf`. Properties not in the schema are allowed. `format` is not checked. **sampling**: `role` is `user` or `assistant`, `model` is a string, `content` is a content block or an array of them, and the whole is readable as an MCP `CreateMessageResult`. **roots**: `roots` is an array of objects with a string `uri`, readable as an MCP `ListRootsResult`. An elicitation answer MUST also be readable as an `ElicitResult`. Nothing else is checked. | MCP 2026-07-28 (elicitation, sampling, roots, multi round-trip requests) | unit, conformance |

## tasks/cancel

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-040 | `tasks/cancel` on any instance MUST end a queued, running or waiting task at once by the move with status `cancelled`, whoever owns it, and return an empty acknowledgement. It does not wait for the tool to stop. | §6.5, DD-9 | conformance, CH-01 |
| PRO-041 | `tasks/cancel` of a task that has already ended, including one that ends while the call runs, MUST be acknowledged and change nothing. | §7, DD-9 | conformance |
| PRO-042 | Cancel of a task whose owner is dead but not yet reaped MUST end as `cancelled`. | §7 | conformance |
| PRO-043 | After a cancel move this instance won, it MUST count the task in `mcptasks.tasks.terminal` and run the terminal callback, if one is registered (HST-031), with the data read after the move (STO-019). The acknowledgement MUST NOT wait for the callback. A failed read or callback is logged and dropped. | §11.2, §12, DD-7 | unit |
| PRO-044 | After a cancel move this instance won, it MUST request cancellation of the task through the cancellation registry (Execution) before the tool's token is cancelled and before the acknowledgement, without waiting for the tool. A tool running on this instance then ends with the invoker's token cancelled, so its run is not reported as a failure (PRO-052). | §6.5, EXE-002 | unit |

## Running a claimed task

Protocol implements the tool invoker contract (Execution).

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-050 | A claimed task MUST run on the claiming instance by sending the stored call to an in-process MCP server. This replayed call MUST NOT go through the checks of `tools/call` and admission and MUST create no second task. Nothing in a client's request can make it count as a replay. | DD-9, DD-5 | unit |
| PRO-051 | During a replayed run the tool's user MUST have the claims `iss` and `sub` with the stored owner's issuer and subject, and no other claim from the original token. The user is authenticated. | DD-9, §15 Q6 | unit |
| PRO-052 | The invoker MUST return a tool result, with or without `isError`, as a successful outcome and a JSON-RPC error as a failed outcome with the error object. This also holds when a filter of the host answers the replayed call itself. A cancellation exception (`OperationCanceledException`) thrown by the tool, or by an alternate-result `tools/call` filter after the library's filters, while the invoker's token is not cancelled MUST be treated as an ordinary tool exception: a result with `isError: true`. The invoker MUST throw when the request cannot be unprotected or read (including a format refused by PRO-071), or the run ends with neither a result nor an error. It MUST NOT end before the tool has ended, also when its token is cancelled. | DD-9, EXE-031 | unit |
| PRO-053 | The `CancellationToken` the tool receives MUST be cancelled when the invoker's token is cancelled. | DD-9, §6.5 | unit, CH-01 |
| PRO-054 | Each input request of a running tool (elicitation, sampling, roots) that the client declared support for (PRO-058) MUST be passed once to the task input contract, with the SDK's request key as the request ID. An answer returned MUST reach the waiting call. No answer, or a failure, MUST answer it with action `cancel`: an elicitation returns that action, a sampling or roots call throws because the answer is not its result. A wait the tool itself cancels ends as cancelled. | DD-9, §6.4, EXE-025 | unit, CH-02 |
| PRO-055 | A progress notification with a message from a running tool MUST be reported as a status message of the task. | DD-9, EXE-030 | unit |
| PRO-056 | Stored tool results, error objects, input requests and answers MUST be the UTF-8 JSON of the corresponding MCP objects, not protected by the library: only the stored request is (PRO-009). | DD-9, §5 | unit |
| PRO-057 | Protocol implements the tool catalog contract (ControlPlane): the names of the tools in the MCP server options' tool collection, as stored in a task. Tools served only by a custom handler are not in it. Per-session changes to the server options do not change it, nor the server that runs a claimed task. | CTL-024, DD-9 | unit |
| PRO-058 | An input request of a running tool MUST NOT be stored or sent unless the client declared support for it on the `tools/call` that created the task (the capabilities in the stored request metadata, PRO-009; what later requests declare does not count). Needed are: for elicitation, the `elicitation` capability with the request's mode, `form` (also when the request names none; an empty `elicitation` object declares `form` only) or `url`; for sampling, `sampling`, and `sampling.tools` when the request has `tools` or `toolChoice`; for roots, `roots`. Any other method MUST be refused. A refused request MUST make the tool's call throw `InvalidOperationException`, as the SDK does outside a task, and leave the task as it was; a tool that does not catch it ends as with any other tool exception (`completed` with `isError: true`). During the run, the client capabilities the tool's server reports are those declared on that call. | MCP 2026-07-28 (multi round-trip requests, elicitation, sampling), DD-9 | unit, conformance |

## subscriptions/listen

The library sends no `notifications/tasks`. For a client that declares the tasks extension the SDK
acknowledges the request without any task ID.

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-070 | A `subscriptions/listen` request under a protocol revision of 2026-07-28 or later whose `notifications.taskIds` is present, not `null` and not an empty array, from a client that does not declare the extension `io.modelcontextprotocol/tasks` on the request, MUST fail with `-32021`, naming the extension in `data.requiredCapabilities`, before any acknowledgement. Over HTTP the status is 400. Every other `subscriptions/listen` request is left to the SDK. | MCP tasks extension (task status notifications) | unit, conformance |

## HTTP transport

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-060 | A request for an endpoint of the SDK's `MapMcp` that has an `Origin` header MUST be answered with HTTP status 403, without running anything of MCP, unless the header has exactly one value that equals, ignoring case, one of the allowed origins. The allowed origins MUST be empty by default; there are no wildcards. A request without the header MUST pass. Other endpoints of the host MUST NOT be affected. The check needs no call of the host and applies whatever authorization the host requires of the endpoint. A request that routing matches to no MCP endpoint, such as `GET` in stateless mode, keeps routing's answer. | MCP 2026-07-28 (Streamable HTTP, security) | unit, conformance |
| PRO-061 | A JSON-RPC request POSTed to an endpoint of the SDK's `MapMcp` whose `params._meta` names `io.modelcontextprotocol/protocolVersion` 2026-07-28 or later, with an `MCP-Protocol-Version` header that is absent, empty or names an older revision the server implements, MUST be answered with HTTP status 400 and the JSON-RPC error `-32020`, echoing the request ID, without running anything of MCP: nothing is read, written or stored. The host's authorization of the endpoint and PRO-060 apply first. Any other header value that differs is refused under PRO-064 or PRO-066. A request whose `_meta` names no revision or an older one, and a notification, MUST NOT be affected, so clients of earlier revisions, with or without the header, are served as before. | MCP 2026-07-28 (Streamable HTTP, protocol version header, server validation) | unit, conformance |

## Protocol rules the SDK provides

The SDK keeps these rules; the rows hold them across SDK upgrades. They are about a server built with
`WithDurableTasks`. PRO-064…067 are about HTTP; except for PRO-066, they are about a request whose
`MCP-Protocol-Version` header names a revision of 2026-07-28 or later.

| ID | Requirement | Source | Verified by |
|---|---|---|---|
| PRO-062 | `server/discover` MUST be answered, from a client with or without the tasks extension, with a result that lists revision 2026-07-28 in `supportedVersions` and advertises `io.modelcontextprotocol/tasks` in `capabilities.extensions`. | MCP 2026-07-28 (versioning, discovery), tasks extension | conformance |
| PRO-063 | `tasks/get`, `tasks/update` and `tasks/cancel` from a client that does not declare the extension on the request MUST fail with `-32021`, naming the extension in `data.requiredCapabilities`, and change nothing. Over HTTP the status MUST be 400 for a request under 2026-07-28 or later. | MCP tasks extension | conformance |
| PRO-064 | A request without the `Mcp-Method` header or with one other than its `method`, and a `tools/call`, `tasks/get`, `tasks/update` or `tasks/cancel` without the `Mcp-Name` header or with one other than `params.name` (`tools/call`) or `params.taskId` (`tasks/*`), MUST be answered with HTTP status 400 and `-32020`, and nothing is run or changed. So is a request whose `_meta` names a revision other than its header's, where the server implements the header's. | MCP 2026-07-28 (Streamable HTTP, server validation), tasks extension | conformance |
| PRO-065 | A request without `params._meta`, or without `io.modelcontextprotocol/protocolVersion` or `io.modelcontextprotocol/clientCapabilities` in it, MUST be answered with HTTP status 400 and `-32602`, and nothing is run. | MCP 2026-07-28 (per-request metadata) | conformance |
| PRO-066 | A request whose `MCP-Protocol-Version` header names a revision the server does not implement MUST be answered with HTTP status 400 and `-32022`, with `data.supported` (the implemented revisions the client can retry with, which include 2026-07-28) and `data.requested`, and nothing is run. | MCP 2026-07-28 (versioning) | conformance |
| PRO-067 | A request for a method the server does not implement MUST be answered with HTTP status 404 and `-32601`. | MCP 2026-07-28 (Streamable HTTP) | conformance |
| PRO-068 | No reply MUST carry an error code from `-32099` to `-32020` other than `-32020`, `-32021` and `-32022`. | MCP 2026-07-28 (error codes) | conformance |
| PRO-071 | An instance MUST accept a stored request only in the format it writes (PRO-009): with a request protector only tool version `1`, without one only tool version `2`. A request in the other format MUST be refused with an `InvalidOperationException` whose message names the row's format and what the instance is configured for and says the queue must be drained before request protection is switched; it is handled as any other unreadable request (PRO-052). A request that fails to unprotect is refused the same way as before. | DD-12 | unit |
