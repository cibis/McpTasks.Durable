# Authentication: verifying bearer tokens

What a host has to do so that every task belongs to a verified caller. The requirements are REF-015
to REF-025 in `docs/specs/reference.md`, HST-030 and HST-038 in `docs/specs/hosting.md` and PRO-051
and PRO-060 in `docs/specs/protocol.md`. The working example is `samples/McpTasks.Sample.Authenticated`
(its README is the exact configuration surface). Its contrast is the header-trust mode of
`samples/McpTasks.Sample.Server` (`Sample__TrustOwnerHeader`): that mode is for tests only, anyone
can claim to be anyone.

## The flow

The MCP authorization specification (revision 2026-07-28) makes the MCP server an OAuth 2.1
**resource server**. It does not issue tokens; an authorization server does (Microsoft Entra ID,
Keycloak, Auth0, ...).

1. The client calls `/mcp` without a token. The server answers `401` with
   `WWW-Authenticate: Bearer resource_metadata="<url>"`.
2. The client reads the protected resource metadata (RFC 9728) at that URL:
   `{"resource": ..., "authorization_servers": [...], "bearer_methods_supported": ["header"]}`.
3. The client talks to the authorization server (registration, PKCE, `resource` parameter) and gets an
   access token whose audience is this server.
4. The client sends `Authorization: Bearer <token>` on **every** request, never in the query string.
5. The server verifies the token. Only then does MCP processing start.

Step 3 is the work of the client and the authorization server; this guide and the sample cover
steps 1, 2 and 5 and what step 4 requires of the server.

## What the host must do, what the library does

| Duty | Who |
|---|---|
| Verify signature, issuer, audience, lifetime of the token; answer `401` with the challenge; serve the metadata; keep health endpoints anonymous | **the host** (the sample uses `Microsoft.AspNetCore.Authentication.JwtBearer`) |
| Refuse to start without authority, audience and resource URL (fail closed) | the host |
| Check the `Origin` header on `/mcp` (403 unless allow-listed; runs whatever the authorization) | the library (PRO-060, `AllowedOrigins`, HST-039) |
| Take the task owner from the authenticated user: (issuer `iss`, subject `sub`), and refuse a caller without them (HST-030, HST-038) | the library's default owner resolver |
| Show a caller only its own tasks; another caller's task id gives the same not-found as an unknown id | the library (DD-9) |
| Give the tool a user in a replayed run | the library: only `iss` and `sub` (PRO-051) |

The host registers **no** owner resolver in the common case. To change the scope use an owner option
(next section) or, for anything else, register one `IMcpTaskOwnerResolver` (HST-030); never let it
read a header the client controls.

## Owner options

The owner of a task is decided by one `IMcpTaskOwnerResolver`. Three choices are set on the options, so
the common cases need no class (HST-042, DD-12):

| Choice | Owner | Isolation |
|---|---|---|
| default | the token's issuer and subject | each user sees only their own tasks |
| `o.OwnerBy("<claim>")` | the token's issuer and the value of that claim (a tenant, an organisation) | everyone with the same claim value shares the tasks of that tenant; different tenants are isolated. A token without the claim is refused like one without `sub`. |
| `o.OwnerShared("<name>")` | one fixed owner for every caller; no authentication needed | none: every caller who can reach the server sees and cancels every task. One warning is logged at start. |
| a registered `IMcpTaskOwnerResolver` | whatever it returns | yours; it wins over all three options |

`OwnerBy` and the default need an authenticated user: the host verifies tokens as above.
`OwnerShared` is for a trial or a trusted internal server only.

## The replayed run and its user

A tool that runs as a task runs on a replay of the stored call, possibly on another instance and
after the original request is long over. The token is not stored. The tool's user is rebuilt from the
stored owner and has exactly two claims, `iss` and `sub`, authenticated (PRO-051). So a tool cannot
read `scp`, `roles`, `email`, `tid` or the token itself in a task. If a tool needs more, look the
facts up from `iss` and `sub` (your own store, or the identity provider with a token of your own
service), and do not pass the received token on. The sample tool `whoami` shows exactly this: run as
a task it reports `claimTypes` `["iss","sub"]`.

## The sample's settings

Full table in `samples/McpTasks.Sample.Authenticated/README.md`. In short:

| Key | Default | Meaning |
|---|---|---|
| `Authentication:Authority` | required | Authority URL, `https`. Discovery gives keys and issuer. |
| `Authentication:Audience` | required | Value the token's `aud` must contain. |
| `Authentication:ResourceUrl` | required | Public URL of `/mcp`; becomes `resource` and the metadata URL in the challenge. |
| `Authentication:RequireHttpsMetadata` | `true` | `false` only for local tests. |
| `Authentication:ClockSkewSeconds` | `60` | Tolerance on `exp` and `nbf`, 0 to 600. |
| `Authentication:KeyRefreshIntervalMinutes` | `15` | 5 to 1440. How old the cached signing keys may get before a background refresh; bounds how long a removed key is still accepted. |
| `Authentication:UnknownKeyRefreshSeconds` | `30` | 1 to 300. Minimum gap between key refreshes forced by a token with an unknown key id; bounds how long a new key is refused. |
| `Authentication:AllowedOrigins:n` | none | Browser origins allowed on `/mcp`. |

A token is accepted only when its signature verifies against the authority's published keys, `iss`
equals the discovery document's issuer, `aud` contains the audience exactly, `exp` is present and not
past (beyond the skew) and `sub` is non-empty. The server never forwards the token.

## Sources and verification

**MCP authorization specification, revision 2026-07-28** (`modelcontextprotocol.io/specification/2026-07-28/basic/authorization`,
also 2025-11-25 for comparison). The client flow: `401` with `WWW-Authenticate: Bearer resource_metadata=...`
or the well-known URI (RFC 9728); authorization server metadata through RFC 8414 or OpenID discovery
(clients MUST support both); PKCE with `S256`, and a client MUST refuse an authorization server whose
metadata has no `code_challenge_methods_supported`; the `resource` parameter (RFC 8707) MUST be sent in
authorization and token requests; registration by Client ID Metadata Documents (SHOULD), pre-registration
(SHOULD be supported) or Dynamic Client Registration (MAY; the 2026-07-28 text calls it deprecated and kept
for backwards compatibility); in 2026-07-28 the client also records the issuer and validates `iss` in the
authorization response (RFC 9207). What a server MUST accept: only tokens whose audience is itself, a `401`
for invalid or expired tokens, the token only in the `Authorization` header. This sample does all of that
(see its README).

**C# SDK `ModelContextProtocol` 2.4.0** (XML docs of `ModelContextProtocol.Core.xml` in the NuGet cache). It has an
OAuth client: `HttpClientTransportOptions.OAuth` takes `ClientOAuthOptions` (`ClientId`, `ClientSecret`,
`RedirectUri`, `Scopes`, `ClientMetadataDocumentUri`, `DynamicClientRegistration`, `AuthServerSelector`,
`ScopeSelector`, `AdditionalAuthorizationParameters`, `TokenCache`) and `ClientOAuthProvider`. It requires
`S256` in the authorization server metadata and fails otherwise. The authorization step is a callback:
`AuthorizationCallbackHandler` receives `AuthorizationCallbackContext` (`AuthorizationUri`, `RedirectUri`)
and returns an `AuthorizationResult` (`Code`, `State`, `Iss`); the SDK requires `State` to match and checks
`Iss` (RFC 9207) when present. The older `AuthorizationRedirectDelegate` returns only the code and skips
state and `iss` checks; the two cannot be set together. The default handler asks a person to paste the
redirect URL. So it **can run headless**: a custom handler may follow the authorization URI with an
`HttpClient` against Keycloak's login form, or drive a browser, and capture the redirect. Whether the SDK
sends the `resource` parameter is not stated in the XML docs (not verified).

**Keycloak** (`keycloak.org/downloads`, `keycloak.org/securing-apps/mcp-authz-server`, `quay.io` tag list):
version 26.8.2, pinned (image `quay.io/keycloak/keycloak:26.8.2`).
Docs: full MCP support is stated for revision 2025-03-26, later revisions including 2026-07-28 are marked
experimental. Realm import at start: `start-dev --import-realm` with files in `/opt/keycloak/data/import/`
(verified). PKCE: supported; `S256` listed in discovery; with `pkce.code.challenge.method=S256` on the client a
request without a challenge is refused (verified). Dynamic client registration: supported, anonymous access is
governed by the realm's client registration policies (trusted hosts, allowed client scopes; the test realm trusts `localhost`, `127.0.0.1` and `github.com`, the last only so that the MCP Inspector, whose `client_uri` is on github.com, can register; a real deployment must not copy this); verified with
the realm file (`POST <issuer>/clients-registrations/openid-connect`, `201`). Client ID Metadata Documents:
experimental feature `cimd`, off; discovery has no `client_id_metadata_document_supported` (verified).
`resource` parameter: experimental feature `resource-indicators` (off); without it Keycloak ignores `resource`
(the docs say so; not verified), so the realm puts the audience in by an **audience mapper** in a client scope
that is a realm default (verified: the token has `aud` `http://127.0.0.1:18200/mcp`). Key rotation through the
admin REST API (verified): `POST /admin/realms/mcptasks/components` with `providerId` `rsa-generated`,
`providerType` `org.keycloak.keys.KeyProvider`, `parentId` the realm id and `config` `priority` `["200"]`
(higher than the 100 of the built-in key); then `<issuer>/protocol/openid-connect/certs` lists both
signature keys and new tokens carry the new `kid`. The admin token comes from realm `master`, client
`admin-cli`, the throwaway admin.

## What can be proven locally with a real provider, and what cannot

The profile `auth` of `deploy/compose` (REF-029 to REF-032) gives a real OpenID Connect provider and a real
login. With it these are provable. Verified by hand against the sample: discovery and key fetch from a real
`issuer`; a token with the right audience is accepted; a token for another audience is `401`; no token
is `401` with the challenge; the claims `iss`, `sub`, `exp`, `aud`, `preferred_username`, `email`; a new
signing key added while the sample runs is picked up after one refused request. Verified only at the
provider (not end to end): registration by DCR, the refusal of an authorization request without a PKCE
challenge, loopback redirects with any port. Not part of the manual verification: the full authorization
code flow with PKCE through the login page. Not provable with it: Microsoft Entra ID behaviour, TLS and public
DNS, Client ID Metadata Documents, the `resource` parameter at the authorization server (Keycloak ignores
it), refresh token rotation, multi-tenant issuers, production Keycloak settings. The browser-less login
(`password` grant) is a shortcut for tests, not the MCP flow; the real flow is the authorization code
with PKCE through the login page.

## Trial against Microsoft Entra ID (manual, not verified)

For you to follow in your own tenant; nothing here is verified (not verified: needs a tenant). Replace the
names in angle brackets. Nothing is deployed: the sample runs on your machine and the token comes from
the Azure CLI. Use a throwaway tenant or a development one, and delete the registrations afterwards.

1. Register the API application (the resource). In the portal, Microsoft Entra ID, App registrations,
   New registration, name `mcptasks-api`, single tenant (not verified: needs a tenant).
2. Open "Expose an API": set the Application ID URI (default `api://<api-app-id>`), then Add a scope
   named `access_as_user` (admins and users may consent) (not verified: needs a tenant).
3. Open the Manifest of the API application and set `requestedAccessTokenVersion` to `2`
   (`api.requestedAccessTokenVersion` in the Microsoft Graph manifest), save. Without it the access
   token is version 1.0 (not verified: needs a tenant).
4. Register a client application `mcptasks-client` (public client; platform "Mobile and desktop",
   redirect `http://localhost`), and under API permissions add `mcptasks-api` / `access_as_user`
   (not verified: needs a tenant).
5. Let the Azure CLI ask for the API: in the API application's "Expose an API", add the Azure CLI's
   application ID (`04b07795-8ddb-461a-bbee-02f9e1bf7b46`, the public client ID of the Azure CLI) under
   "Authorized client applications" for the scope, so no consent prompt is needed (not verified: needs a
   tenant; the ID is as published by Microsoft and is not verified here).
6. Get a token without deploying anything (not verified: needs a tenant):
   ```bash
   az login --tenant <tenant-id> --allow-no-subscriptions
   az account get-access-token --scope api://<api-app-id>/access_as_user --query accessToken -o tsv > token.txt
   ```
7. Look at the token (it is not a secret you should share): decode the middle part and check `iss`, `aud`,
   `ver`, `sub`, `oid`, `tid`, `exp` (for example paste it into a local tool; do not paste it into a web
   service) (not verified: needs a tenant).
8. Run the sample locally against the v2.0 authority (not verified: needs a tenant), with the database
   from `deploy/compose` as in the sample README:
   ```bash
   export Authentication__Authority="https://login.microsoftonline.com/<tenant-id>/v2.0"
   export Authentication__Audience="<audience-as-seen-in-the-token>"
   export Authentication__ResourceUrl="http://localhost:5100/mcp"
   export ASPNETCORE_URLS="http://127.0.0.1:5100"
   dotnet run
   ```
   Set `Audience` to the exact `aud` you saw in step 7 (see below); do not guess it.
9. Call it (not verified: needs a tenant): the `curl` of the sample README with
   `Authorization: Bearer $(cat token.txt)`. Expected: the request reaches MCP processing. A token with
   another audience, or none, gives `401`.

**Publishing the scope** (REF-039). A client such as the MCP Inspector sends no `scope` in its authorization
request unless the server publishes one, and Microsoft Entra ID refuses a request without it
(`AADSTS900144`). Set `Authentication__Scopes` (space or comma separated; empty by default) to the scope the API
requires, for example `export Authentication__Scopes="api://<application-id>/<scope-name>"`. The sample then lists
it as `scopes_supported` in `/.well-known/oauth-protected-resource` and as `scope="..."` in the `WWW-Authenticate`
challenge of every 401. The setting only publishes the scope; it does not change which tokens are accepted
(not verified: needs a tenant).

**v1.0 versus v2.0 tokens** (not verified: needs a tenant). The version of the access token is a property of
the API application (`requestedAccessTokenVersion`: `null` or `1` gives v1.0; `2` gives v2.0), not of the
endpoint the client used. v1.0 tokens have `iss` `https://sts.windows.net/<tenant-id>/` and an `aud` that is
the Application ID URI or the application ID (a GUID), depending on how the client asked; v2.0 tokens
have `iss` `https://login.microsoftonline.com/<tenant-id>/v2.0` and an `aud` that is the application ID (a GUID),
not the URI. The sample needs `iss` to equal the `issuer` of the discovery document of
`<authority>`, so use the v2.0 authority and the v2.0 token, and set `Audience` to the `aud` value seen in the
token. A v1.0 token against the v2.0 authority fails on the issuer.

**Claims to check**: `sub` is pairwise (different per application for the same user), so the owner
(`iss`, `sub`) differs between two applications for the same person; `oid` is the stable user object ID across
applications in the tenant; `tid` is the tenant. The sample uses `iss` and `sub` only. If you need a tenant-wide
identity, a custom owner resolver using `tid` and `oid` is the place (HST-030), a decision for you (not verified:
needs a tenant).

**Record afterwards**: the Azure CLI and `dotnet` versions; the `ver`, `iss`, `aud` shapes you saw (with the
tenant and application IDs removed); whether step 5 avoided the consent prompt; the status of the call
with a v2.0 token, with a v1.0 token (set `requestedAccessTokenVersion` back to `null` to see it), with no
token, and with a token for another application; whether `oid` and `sub` differ as described; the time to the
first `401` after you remove the user's access; anything the sample refused that you expected it to accept.
Then delete both registrations.

## Microsoft Entra ID (summary, all not verified: needs a tenant)

- Register an application for the MCP server (the resource) and expose an application ID URI or
  application ID; use it as `Authentication:Audience` (not verified).
- Authority: the v2.0 issuer `https://login.microsoftonline.com/<tenant-id>/v2.0` (not verified). Do
  not mix v1.0 and v2.0 tokens: their `iss` and `aud` forms differ, and the access token version is
  set in the application manifest (`requestedAccessTokenVersion`) (not verified).
- The `sub` of an Entra token is pairwise per application; use the same application for a user across
  instances, and expect a different `sub` for the same person in another application (not verified).
- Multi-tenant authorities (`common`, `organizations`) have no single issuer; this sample needs one
  fixed issuer, so use a tenant-specific authority (not verified).
- A client must request the scope of this resource, e.g. `<audience>/.default` (not verified).

## Any other OpenID Connect authority

- Authority = the issuer URL, such that `<authority>/.well-known/openid-configuration` exists and its
  `issuer` equals the authority and the `iss` of the tokens exactly (including a trailing slash or its
  absence).
- The access token must be a signed JWT (for example RFC 9068) with `aud` set to this server. Some
  authorities issue opaque tokens or put the resource only in a custom claim, or need a setting (an API
  or resource indicator) before `aud` is filled. This sample cannot use those.
- Keys rotate and get revoked; see "Key rotation and revocation" below.

### Key rotation and revocation (REF-033)

The sample caches the keys from discovery and does not fetch them per request. Behaviour against Keycloak:

- **New key (normal rotation).** A token with an unknown key id is refused (`401`) and starts a background
  refresh; an immediate retry is refused again, a retry about a second later is accepted. Refreshes forced this
  way are at most one per `Authentication:UnknownKeyRefreshSeconds` (default 30), so a second rotation inside
  that window waits for it. Clients: retry after a rotation with a pause of 1 to 2 s, for up to about 40 s.
- **Removed key (revocation).** The keys are also refreshed in the background when older than
  `Authentication:KeyRefreshIntervalMinutes` (default 15), started by a request. A key the authority removed is
  refused no later than that interval plus about a minute after the removal. Until then it is still accepted:
  a restart ends it at once. The library's "last known good" fallback, which would keep a removed key for an
  hour, is switched off. The defaults: 15 minutes is a short window for a compromise and costs one discovery
  and one key request per 15 minutes per instance; 30 s keeps a rotation quick.
- **Trade-off.** A shorter interval narrows the window and sends more requests to the authority (the library
  minimum is 5 minutes); a very short `UnknownKeyRefreshSeconds` lets tokens with random key ids make the server
  call the authority more often. Access tokens also expire (Keycloak realm here: 300 s), so a revoked key
  affects only tokens already issued.
- **Not done.** Validating against the live key set on every request, or the authority's revocation or
  introspection endpoints. If you need an instant cut-off, restart the instances or use a short token lifetime.

## Checklist

- TLS in front of the server (the sample listens on plain `http`); an `https` authority.
- Audience set and checked; a distinct audience per MCP server; the client sends the `resource`
  parameter.
- Short token lifetime (the authorization server's setting), clock skew as small as your clocks allow.
- No token passthrough: never send the received token to another service; use a token of your own.
  Never log tokens.
- `Authentication:AllowedOrigins` lists only your browser clients; leave empty for non-browser clients.
- `/health/live`, `/health/ready`, `/health/startup` and the metadata path are anonymous, everything
  else needs a user (fail closed). Do not expose the health paths to the internet if you can avoid it.
- One fixed issuer; no header, query value or body field names a caller.
- Data Protection key ring in the database, protected (see the sample server README).

## How the rejection cases are tested locally

The tests are in `tests/McpTasks.AuthenticatedSample.Tests` (written by the `system-tests` module
from the REF rows and the sample README). They start the sample with
`Authentication__RequireHttpsMetadata=false` against a local test authority that serves a discovery
document and keys, and mint tokens with those keys: wrong signature, issuer, audience, expired, no
`sub`, unsigned, a header-only identity (`X-Sample-Owner`), a second caller's task id, `Origin`. No
account at a real authority is needed.

## What the official specification says (relied on)

From the MCP authorization specification, revision 2026-07-28 (`modelcontextprotocol.io/specification/2026-07-28/basic/authorization`
and its pages Authorization Server Discovery and Security Considerations):

- "A protected MCP server acts as an OAuth 2.1 resource server" (Roles).
- Servers MUST implement RFC 9728 and the metadata MUST include `authorization_servers` with at least
  one entry; a server MUST implement the `WWW-Authenticate` `resource_metadata` challenge on 401 or a
  well-known URI (Authorization Server Discovery). The sample does both: challenge and the root URI.
- The authorization MUST be in every request, in the `Authorization: Bearer` header; tokens MUST NOT be
  in the query string (Access Token Usage).
- Servers MUST validate tokens (OAuth 2.1 5.2), MUST validate they were issued for them as the audience,
  invalid or expired tokens MUST get 401 (Token Handling, Token Audience Binding).
- Servers MUST NOT accept or pass on other tokens; the token received MUST NOT be passed through to an
  upstream API (Access Token Privilege Restriction).

## Not verified

- Everything about Microsoft Entra ID above (no tenant used).
- The token and 401 paths are verified by hand against the Keycloak of the `auth` profile (see above), not
  against any hosted authority. Whether the SDK client sends `resource` is not verified.
- Whether MCP clients accept the root metadata URL when `resource` has a path (`.../mcp`): the
  specification lets the 401 challenge name any URL and says clients use it, but RFC 9728 also expects a
  client to compare `resource` with the URL it called (not verified with real clients).
- Key rotation against a hosted authority. The behaviour in "Key rotation and revocation" is as measured
  against Keycloak; the removal bound of REF-033 is not part of the manual verification.
- That the `scope` parameter in the challenge is not needed: the sample sends none (the specification
  says SHOULD include `scope`; the sample has no scopes).
