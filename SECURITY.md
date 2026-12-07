# Security policy

## Reporting a vulnerability

Please do not open a public issue. Report privately through the repository's confidential
issue feature or by email to the maintainers (address to be published with the first release).
We aim to acknowledge within 3 working days.

## Scope notes

- Queued requests are stored encrypted with ASP.NET Core Data Protection. Every instance must
  share one key ring; the reference deployments keep it in the task database.
- Task reads are owner-scoped. Another owner's task returns the same "not found" as a
  missing task.
- Tools that call payment or messaging APIs must pass their own idempotency keys: a fenced
  instance stops its tools, but the library cannot guarantee exactly-once side effects.

- No credential is stored in this repository. CI, Azure deployments and NuGet publishing use short-lived
  OpenID Connect identities; the development passwords in `deploy/compose` are throwaway defaults for
  databases bound to localhost. See `CONTRIBUTING.md` (Credentials) and `deploy/azure/SETUP.md`.

## Supported versions

Only the latest minor release receives security fixes until 1.0.
