# Authenticated sample publishes the scope it requires

- **Target module:** reference
- **Requested by:** repo
- **Status:** done  <!-- open | accepted | done | declined -->
- **Affects:** authenticated sample (protected resource metadata and 401 challenge), `docs/guides/authentication.md`, a new REF requirement row

## Need

The MCP Inspector sends no `scope` in its authorization request unless the server publishes one, either as
`scopes_supported` in `/.well-known/oauth-protected-resource` or as `scope=` in the `WWW-Authenticate` challenge of the
401 response. Keycloak tolerates the missing scope. Microsoft Entra ID refuses it with
`AADSTS900144: the request body must contain the parameter 'scope'`. The Inspector's own `scope` and `scopes`
configuration keys are ignored. The authenticated sample has no setting for the scope it requires, so it cannot be
used with Entra through the Inspector.

## Proposal

Add a sample setting (for example `Authentication:Scopes`, environment `Authentication__Scopes`, a space or
comma separated list, empty by default, which keeps today's behaviour). When set, the sample publishes the scopes in
`scopes_supported` of the protected resource metadata and in the `scope` parameter of the 401 challenge. Add one
requirement row to `docs/specs/reference.md` and a short paragraph in the authentication guide (including the Entra
example `api://<application-id>/<scope-name>`). The tests module then adds the matching tests.

## Impact

Additive. No change to the library or its public API. Default behaviour of the sample is unchanged.

## Decision

Accepted as proposed. Setting `Authentication:Scopes` (`Authentication__Scopes`, space or comma separated, empty by
default) publishes the scopes as `scopes_supported` in the protected resource metadata and as `scope="..."` in the
401 challenge. Specified as REF-039; documented in the sample README and `docs/guides/authentication.md`. The tests
module adds the tests.
