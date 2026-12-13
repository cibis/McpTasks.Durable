# McpTasks.Sample.Authenticated

An MCP server with durable tasks that **verifies bearer tokens** (REF-015 to REF-025). Owned by
`reference`. Not a package. This file is the configuration surface the tests in
`tests/McpTasks.AuthenticatedSample.Tests` rely on: keep it stable.

> **Warning.** The header-trust mode of `samples/McpTasks.Sample.Server`
> (`Sample__TrustOwnerHeader`, header `X-Sample-Owner`) is for tests only: anyone can claim to be
> anyone. Do not copy it. This sample is the one to copy. It never honours `X-Sample-Owner` or any
> other header as an identity.

It works with any OpenID Connect authority (Microsoft Entra ID, Keycloak, Auth0, a local test
authority, …). It contains no secret and no authority-specific code. Read
`docs/guides/authentication.md` for the flow, the duties of the host and the checklist.

## What it does

- `/mcp` accepts only requests with `Authorization: Bearer <access token>`; anything else is `401`.
- The task owner is the pair (`iss`, `sub`) of the verified token, through the library's default
  owner resolver. A caller sees only its own tasks.
- `GET /.well-known/oauth-protected-resource` tells a client where the authorization server is
  (RFC 9728).
- The database is PostgreSQL (default) or SQL Server, with the optional Service Bus broker, exactly
  as in the sample server (REF-024, REF-040; its README, **The broker**).

## Configuration

Environment variables use `__` for `:` (`Authentication__Authority`). The server refuses to start
(exit code other than 0, a message naming the key, no port opened) when a required key is missing
or invalid. `migrate` and `prestop` need no `Authentication__*` key.

| Setting | Default | Required | Meaning |
|---|---|---|---|
| `Authentication__Authority` | none | **yes** | The authority (issuer) URL. Absolute `https` URL; `http` only with `RequireHttpsMetadata=false`. Its OpenID Connect discovery document (`<authority>/.well-known/openid-configuration`) supplies the signing keys and the issuer. |
| `Authentication__Audience` | none | **yes** | The value the token's `aud` claim must contain, compared exactly. Not blank. |
| `Authentication__ResourceUrl` | none | **yes** | The public URL of the MCP endpoint, as clients use it, e.g. `https://mcp.example.com/mcp`. Absolute `http` or `https`, no fragment. Published as `resource` in the metadata; its scheme and authority form the metadata URL in the challenge. |
| `Authentication__RequireHttpsMetadata` | `true` | no | `true` or `false`. `false` only for local tests: lets the authority be `http`. |
| `Authentication__ClockSkewSeconds` | `60` | no | Whole number 0 to 600: tolerance on `exp` and `nbf`. |
| `Authentication__KeyRefreshIntervalMinutes` | `15` | no | Whole number 5 to 1440 (REF-033): the cached signing keys are refreshed in the background when older than this. A key the authority removed is refused after about this long (plus up to a minute). Shorter means more requests to the authority. |
| `Authentication__UnknownKeyRefreshSeconds` | `30` | no | Whole number 1 to 300 (REF-033): at most one key refresh per this many seconds when a token names an unknown key id. A new key is accepted after about this long. |
| `Authentication__Scopes` | empty | no | The scopes the API requires, separated by spaces and/or commas (REF-039). When set, they are published as `scopes_supported` in the protected resource metadata and as `scope="..."` in every 401 challenge, so clients such as the MCP Inspector request them (Microsoft Entra ID needs one, e.g. `api://<application-id>/<scope-name>`). Empty publishes nothing. It does not change which tokens are accepted. |
| `Authentication__AllowedOrigins__0`, `__1`, … | none | no | Browser origins allowed on `/mcp` (`scheme://host[:port]`, no trailing slash). With none, a request with an `Origin` header is `403`. A request without `Origin` is not affected. The origin check runs before the token check. |
| `ConnectionStrings__Tasks` | none | yes (serving, `migrate`, `prestop`) | As in the sample server. |
| `ConnectionStrings__TasksControl` | unset | no | PostgreSQL only; with `sqlserver` the server fails to start if set. |
| `Tasks__Provider` | `postgresql` | no | `postgresql` or `sqlserver` in any casing; anything else fails the start. |
| `ServiceBus__Namespace` | unset (no broker) | no | As in the sample server: `<namespace>.servicebus.windows.net` turns on the Service Bus broker, with either provider. Tests host the sample in process (`public partial class Program`) with their own broker registered in DI and leave this unset. |
| `ServiceBus__WorkQueueName` | `work` | no | Optional work queue name; blank keeps the default. Used only with `ServiceBus__Namespace`. |
| `ServiceBus__SignalQueueName` | `signals` | no | Optional signal queue name (session-enabled); blank keeps the default. Used only with `ServiceBus__Namespace`. |
| `Sample__ManagedIdentityClientId` | unset | no | Client id of the user-assigned managed identity for Service Bus; blank means the default credential chain. |
| `Tasks__*` | library defaults | no | Every library option, e.g. `Tasks__LeaseSeconds`, `Tasks__TerminationGracePeriodSeconds` (30), `Tasks__PreStopDelaySeconds` (15). |
| `Sample__DataProtectionApplicationName` | `mcp-tasks-sample-authenticated` | no | Must be equal on all instances (the sample calls `UseDataProtection()`, so it needs the key ring in the database). |
| `Sample__DataProtection__KeyVaultKeyId` | unset | no | The full Azure Key Vault key identifier (`https://<vault>.vault.azure.net/keys/<name>`, version optional). When set, the key ring in the database is wrapped with that key, for serving and `migrate`. A malformed value fails the start and names the setting. Unset: keys are stored unprotected, and outside Development one warning is logged at start. |
| `Sample__DataProtection__ManagedIdentityClientId` | unset | no | Client id of a user-assigned managed identity; blank means the default credential chain. No secret is read: only the managed identity or your own sign-in. The identity needs only the permission to wrap and unwrap with that one key. See `docs/guides/data-protection.md`. |
| `ASPNETCORE_URLS` | `http://localhost:5000` | no | The listen address. There is no TLS in the sample: put it behind TLS termination. |

## Run it

The database comes from `deploy/compose` (`deploy/compose/README.md`). Start only the database
service of one profile; the Compose apps are not needed:

```bash
# PostgreSQL (host port 15432, MCPTASKS_DB_PORT)
docker compose -f deploy/compose/compose.yaml --profile postgres up -d --wait db
# SQL Server (host port 11433)
docker compose -f deploy/compose/compose.yaml --profile sqlserver up -d --wait db-sqlserver
```

Then migrate once with the schema owner, and serve with the application role. With the PostgreSQL
profile the development credentials of `deploy/compose/README.md` apply (the role `mcptasks_app`
can log in there). For SQL Server see the sample server README and `docs/guides/sqlserver.md`.

```bash
cd samples/McpTasks.Sample.Authenticated
export ConnectionStrings__Tasks="Host=127.0.0.1;Port=15432;Database=mcptasks;Username=mcptasks_owner;Password=owner-dev-password"
dotnet run -- migrate                      # schema, key ring, first key; exit code 0 on success

export ConnectionStrings__Tasks="Host=127.0.0.1;Port=15432;Database=mcptasks;Username=mcptasks_app;Password=app-dev-password"
export Authentication__Authority="https://login.example.com/realms/demo"
export Authentication__Audience="mcp-tasks-demo"
export Authentication__ResourceUrl="http://localhost:5100/mcp"
export ASPNETCORE_URLS="http://127.0.0.1:5100"
dotnet run
```

For SQL Server add `export Tasks__Provider=sqlserver` and SqlClient connection strings, as in the
sample server README. For a local authority on `http`, add
`export Authentication__RequireHttpsMetadata=false`. Graceful stop: `dotnet run -- prestop` with
the same environment, then stop the process (same as the sample server).

## Against the Keycloak profile (a real provider, REF-029 to REF-032)

`deploy/compose` has a throwaway Keycloak (profile `auth`; users, clients, audience and ports in
`deploy/compose/README.md`). Start it with the PostgreSQL database, in one project, then run the
steps above with this authority:

```bash
docker compose -p mcptasks-auth -f deploy/compose/compose.yaml --profile auth --profile postgres up -d --wait keycloak db
export Authentication__Authority="http://127.0.0.1:18180/realms/mcptasks"
export Authentication__Audience="http://127.0.0.1:18200/mcp"
export Authentication__ResourceUrl="http://127.0.0.1:18200/mcp"
export Authentication__RequireHttpsMetadata=false
export ASPNETCORE_URLS="http://127.0.0.1:18200"
```

Get a token without a browser (tests only) and call it:

```bash
TOKEN=$(curl -s -X POST http://127.0.0.1:18180/realms/mcptasks/protocol/openid-connect/token \
  -d grant_type=password -d client_id=mcp-test-client -d username=alice -d password=Alice-Throwaway-1 \
  | python -c "import json,sys;print(json.load(sys.stdin)['access_token'])")
curl -i -X POST http://127.0.0.1:18200/mcp -H "Authorization: Bearer $TOKEN" ...   # headers as below
```

Verified: the token of `mcp-test-client` is accepted (the request reaches MCP processing); the token
of `mcp-other-client` (`aud` `http://127.0.0.1:18299/other`) is `401 invalid_token`; no token is `401`
with the `resource_metadata` challenge; after a new signing key is added in Keycloak, the first
request with a token signed by it is `401`; the refresh runs in the background, so an immediate retry
is refused again and a retry after about a second is accepted. A client that gets `401` after a rotation
should retry with a pause of a second or two for up to `UnknownKeyRefreshSeconds` (default 30 s); a
second rotation inside that window waits for it. A key the authority removes stays accepted until the
next automatic refresh, at most `KeyRefreshIntervalMinutes` (default 15) plus about a minute (REF-033).
Stop everything with `down --volumes --remove-orphans` and the same `-p` and profiles.

## Endpoints

| Path | Authentication | Answer |
|---|---|---|
| `POST /mcp` | **Bearer token required** | MCP, stateless Streamable HTTP, revision 2026-07-28. |
| `GET /.well-known/oauth-protected-resource` | none | `200 application/json`: `{"resource":"<ResourceUrl>","authorization_servers":["<Authority>"],"bearer_methods_supported":["header"]}`, plus `"scopes_supported":[...]` when `Authentication__Scopes` is set. |
| `GET /health/live`, `/health/ready`, `/health/startup` | none | `200 Healthy` or `503 Unhealthy`, as in the sample server. |
| any other path | required where an endpoint exists | Fail closed. |

## What a client must send

Every request to `/mcp`:

```
Authorization: Bearer <access token>
Content-Type: application/json
Accept: application/json, text/event-stream
MCP-Protocol-Version: 2026-07-28
Mcp-Method: tools/call            (the JSON-RPC method)
Mcp-Name: whoami                  (the tool name; for tasks/* the task ID)
```

and the body as in `samples/McpTasks.Sample.Server/README.md` (**Calling it**), with the tasks
extension capability in `_meta` so that the call becomes a task. The token goes in the header only,
never in the query string (a token there is ignored: the request is `401`).

A token is accepted only when all of these hold:

1. its signature verifies against the keys in the authority's discovery document (an unsigned
   token, `alg` none, is refused);
2. `iss` equals the `issuer` of that discovery document;
3. `aud` contains exactly `Authentication__Audience`;
4. `exp` is present and not past by more than `ClockSkewSeconds` (and `nbf`, if present, is not
   ahead of now by more than the skew);
5. it has a non-empty `sub`.

## Refusals

| Request | Answer |
|---|---|
| `/mcp` without `Authorization`, or with a scheme other than `Bearer` | `401`, `WWW-Authenticate: Bearer resource_metadata="<ResourceUrl scheme+authority>/.well-known/oauth-protected-resource"` (with `, scope="<scopes>"` appended when `Authentication__Scopes` is set, in both 401 forms) |
| `/mcp` with a Bearer token that fails any rule above (wrong signature, issuer, audience, expired, no `sub`, malformed) | `401`, `WWW-Authenticate: Bearer error="invalid_token", resource_metadata="<same URL>"`; empty body |
| `/mcp` with an `Origin` header that is not allowed, whatever the token | `403` (the origin check runs first) |
| `tasks/get`, `tasks/update`, `tasks/cancel` with a valid token for a task of another caller | The same not-found error as for an unknown task id; the task is unchanged. |

For `<ResourceUrl scheme+authority>`: with `ResourceUrl=http://localhost:5100/mcp` the URL is
`http://localhost:5100/.well-known/oauth-protected-resource`.

## Tools

| Tool | Arguments | Behaviour |
|---|---|---|
| `sleep` | `seconds` (1 to 600) | Waits, honouring cancellation. Result text `slept <seconds> s`. Another `seconds` is an error result. |
| `whoami` | none | Result text is JSON: `{"iss":"<issuer>","sub":"<subject>","claimTypes":["iss","sub"]}`, read from the user the running tool sees. Run as a task (the call that creates it carries the tasks capability), the tool runs on a replay of the stored call and its user has **only** `iss` and `sub`: `claimTypes` is exactly `["iss","sub"]` and no other claim of the token (such as `scp`, `email`, `aud`) is present. |

## Not in this sample

No per-tool authorization or scopes, no token exchange, no metadata at the path-suffixed well-known
URL (`/.well-known/oauth-protected-resource/mcp`; the 401 challenge names the root URL, which MCP
allows), no TLS, no metrics endpoint, no logs contract. The key ring is stored **unencrypted** in
the task database: protect it in production (see the sample server README).
