# Server wiring, Data Protection, retries and logs

What every deployment does the same way, on PostgreSQL and on SQL Server. The database-specific parts are
in [postgresql.md](postgresql.md) and [sqlserver.md](sqlserver.md). Requirements are in
`docs/specs/hosting.md` (HST).

## Data Protection

Protecting the stored requests is optional. Without it they are stored as plain JSON and the library works
the same (one warning at start). With `o.UseDataProtection()` the requests are encrypted, and any server may
have to decrypt them, so outside Development:

- configure one key ring that all servers share (`PersistKeysTo…`); startup fails without one;
- call `SetApplicationName` with the same value on every server. Startup does **not** check this:
  without it, servers whose content root paths differ cannot read each other's requests;
- protect the stored keys, for example with `ProtectKeysWithCertificate`.

A custom `IMcpTaskRequestProtector` needs none of this. Key stores, protecting the keys with Azure Key
Vault, rotation and backup are in `data-protection.md`. The sample calls `UseDataProtection()` and keeps
the ring in the task database (`mcp_server.data_protection_keys`, created by its `migrate`). The
`migrate` command starts no server and needs no key ring of its own.

## Server wiring

- Dispose the host (`await using var app = builder.Build();`), or the log of a failed command may be
  lost; return the exit code of `RunDurableTasksCommandAsync`.
- Map `/health/live`, `/health/ready` and `/health/startup` to the tags `live`, `ready`, `startup`.
- Set `Tasks__TerminationGracePeriodSeconds` to the platform's stop timeout, and
  `HostOptions.ShutdownTimeout` to at least that.
- Run `/app/mcp-server prestop` before stopping, as the server's user and with the same
  configuration. Its endpoint is a socket in the temporary directory, which must be writable;
  otherwise, or for two servers of one application on one machine, set `Tasks__PreStopEndpoint`.
- Authenticate callers so that the user has `iss` and `sub`, or register an
  `IMcpTaskOwnerResolver`.
- For a browser client, list its origin (see the settings below). The MCP endpoint answers `403` to
  a request whose `Origin` header is not listed; a request without the header passes.
- When running a server on your own machine, let it listen on localhost only.

| Setting | Default | Meaning |
|---|---|---|
| `Tasks__AllowedOrigins__0`, `__1`, … | none | The allowed origins, as a browser sends them: `scheme://host`, with `:port` only if it is not the scheme's default, in ASCII, without a trailing slash or path. `*`, `null` and any other form stop the start (HST-039). |

Values the `WithDurableTasks` delegate adds to `AllowedOrigins` join the configured ones. A client on
another origin also needs your CORS policy on the MCP endpoint: listing the origin does not configure
CORS.

## Tools that ask for input

See [input-requests.md](input-requests.md).

## Retrying a tool call

For client and tool authors (PRO-006, PRO-019). What the reply to `tools/call` says about the task:

| Reply | The task |
|---|---|
| `CreateTaskResult` | is stored |
| a refusal (an error with `data.retryAfterSeconds`) | was not stored: retry after that time, with backoff and jitter |
| `-32021`, unknown tool, an error of the owner resolver | was not stored |
| any other `-32603`, or no reply (cancelled request, lost connection) | unknown: it may be stored and run |

Only the replies in the second and third rows guarantee that nothing was stored. After an unknown
outcome a retry can run the tool twice, so make effects that must not repeat idempotent.

## Refusals in the server log

For operators. A server refuses a call it cannot accept now (queue limits, load shedding, a fenced
instance) and a `tasks/get` above the rate limit. That is normal under load: watch the counter
`mcptasks.calls.rejected` (tag `reason`), not the log.

The MCP SDK (2.4.0) nevertheless logs every refusal, with a stack trace, in the category
`ModelContextProtocol.Server.McpServer`, and the library cannot prevent it. These entries are
expected:

| Level | Event ID, name | Written for | Exception message |
|---|---|---|---|
| Error | 1433779783, `ToolCallError` (`"<tool>" threw an unhandled exception.`) | a refused `tools/call` | `The server cannot accept the call now. Retry later.` |
| Warning | 975074943, `LogRequestHandlerException` (`... request handler failed ...`) | a refused `tools/call` | the same |
| Warning | 975074943, `LogRequestHandlerException` | a refused `tasks/get` | `Too many tasks/get requests. Retry later.` |

To drop them, filter on all of:

- the category;
- the event ID;
- the exception type `ModelContextProtocol.McpProtocolException`;
- one of the two exception messages.

`Logging:LogLevel` alone cannot select them: you need a logging provider or log pipeline that filters
on the exception. Do not raise the level of the whole category, because the same events report a tool
that really failed and every other failed request. (The sample's `appsettings.json` sets
`ModelContextProtocol` to `Error`: that hides all the Warning entries, other failed requests
included, and still writes the Error entry of each refused `tools/call`.) The event IDs and names are
the SDK's and may change with its version.
