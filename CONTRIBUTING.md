# Contributing

## Before you start

1. Read [docs/README.md](docs/README.md) to find the part of the design you are touching.
2. Find the module that owns the code. Module boundaries and owners are listed in
   [docs/contracts.md](docs/contracts.md) and `.claude/modules.json`.
3. Behaviour is defined by the module spec in `docs/specs/`. If your change alters behaviour,
   change the spec in the same merge request.

## Rules that reviewers check

- **One owner per contract.** A module's `Contracts/` folder is changed only by that module.
  Need a change in someone else's contract? Open a change request in
  `docs/change-requests/` (template in that folder).
- **Modules depend on contracts, not on each other's internals.**
- **Tests are black-box.** Tests are written from `docs/specs/` and the `Contracts/` folders,
  never from implementation details. Each test names the requirement it covers
  (`[Trait("Req", "STO-012")]`).
- **Both providers or neither.** A change to a guarantee-carrying statement lands for
  PostgreSQL and SQL Server together, with the conformance suite passing on both.
- **Public API changes** update `PublicAPI.Unshipped.txt` and `CHANGELOG.md`.

## Build and test

```bash
dotnet build
powershell -File eng/test-fast.ps1                 # default: the fast subset, about 9 minutes (needs Docker)
dotnet test --filter-not-trait "Category=System"   # full unit + provider run (needs Docker for Testcontainers); long
```

System tests (chaos and load) need Docker Compose locally, or an on-demand Azure environment
(`deploy/azure/SETUP.md` section 20); see `tests/McpTasks.SystemTests/README.md`.

## Credentials

No credential is ever committed: no password, token, API key, key file, certificate, connection string
with a real password, or tool credential store. Three layers enforce it:

1. `.gitignore` excludes the usual files (`.env*`, `.secrets/`, `*.pem`, `*.pfx`, `.azure/`, `.npmrc`, ...).
2. `eng/Test-NoSecrets.ps1` scans what a commit would contain. Enable the pre-commit hook once per clone:
   `git config core.hooksPath .githooks`. Run it by hand with `powershell -File eng/Test-NoSecrets.ps1`.
   A throwaway development default or test fixture is allowed only through `.secretscan-allow`, with a reason.
3. The CI workflows run the same scan and gitleaks over the full history.

CI and releases are written to use short-lived identities (OIDC), not stored secrets. Where the credentials of
your own Azure environments live and how to handle them is in [deploy/azure/SETUP.md](deploy/azure/SETUP.md),
section "Credentials".
If a credential was committed or pushed, treat it as leaked: **revoke or rotate it first**, then remove it;
rewriting history alone does not un-leak it.

## Commits and merge requests

- Conventional, imperative commit subjects (`storage: add finished-task cache bounds`).
- One module per merge request where possible; the prefix is the module scope id.
- CI (`pr.yml`) runs the fast subset on every pull request; the release pipeline runs the full non-system tests on both PostgreSQL and SQL Server. The workflows exist but have not run yet (no repository).

## Working with Claude Code

See [docs/working-with-claude.md](docs/working-with-claude.md).
