# McpTasks.Durable

Durable, multi-instance MCP Tasks for .NET: a queue in PostgreSQL or SQL Server that instances
claim from, crash detection, cross-instance cancellation, and an optional signal broker (Azure Service Bus) that replaces
polling between instances. Five NuGet packages, released as 1.0.0 (the template follows in a later release). **Status: 1.0.0** — core, two providers, the broker (DD-14, DD-15), conformance suite, samples (server, authenticated, runtime board),
Compose, Inspector end-to-end tools and the Azure part (Bicep, scripts, on-demand developer environments,
GitHub workflows, release pipeline). The `pr` workflow runs on every pull request; the Azure tiers (fast and full) have
passed on a hosted runner, and the release pipeline (rehearsal, publish, verification of the published packages) has run there. The Azure tier `broker` runs from local scripts only (no workflow yet). An opt-in scale-to-zero profile of the on-demand developer environment (`Start-AzureEnv.ps1 -Profile scale-to-zero`, SQL Server only, one replica) has run once on Azure. The parity runs (`eng/azure/Invoke-AzureParity.ps1`) pass the same fast, full and inspector stages on Azure SQL both without the broker and with it. The template is not written (`docs/known-issues.md`). Kubernetes is not supported (DD-11).

## Load the minimum (progressive discovery)

Context is loaded on demand. Do not read directories wholesale or the architecture end to end.

1. **Your start file.** The session-start message names your module and its `CLAUDE.md`.
2. **Your spec:** `docs/specs/<module>.md` — the requirements (IDs like `STO-011`) you implement or test.
3. **Contracts you use:** `<Module>/Contracts/README.md` of the modules listed in your start file.
   Never another module's implementation.
4. **Architecture, only when a spec row cites it** (`§6.3` → see `docs/architecture/README.md`).
5. Lost? `docs/README.md` maps questions to files.

## Modules and sessions

Each module is worked on in its own session: `MCPTASKS_MODULE=<id> claude`. A hook enforces that a
session edits only its module's files (`.claude/modules.json`). Without the variable you are in a
repo-level session: read anything, edit only repo-level files.

| id | kind | start file |
|---|---|---|
| hosting | impl | `src/McpTasks.Durable/Hosting/CLAUDE.md` |
| protocol | impl | `src/McpTasks.Durable/Protocol/CLAUDE.md` |
| storage | impl | `src/McpTasks.Durable/Storage/CLAUDE.md` |
| execution | impl | `src/McpTasks.Durable/Execution/CLAUDE.md` |
| control-plane | impl | `src/McpTasks.Durable/ControlPlane/CLAUDE.md` |
| telemetry | impl | `src/McpTasks.Durable/Telemetry/CLAUDE.md` |
| postgresql | impl | `src/McpTasks.Durable.PostgreSql/CLAUDE.md` |
| sqlserver | impl | `src/McpTasks.Durable.SqlServer/CLAUDE.md` |
| servicebus | impl | `src/McpTasks.Durable.AzureServiceBus/CLAUDE.md` (Azure-only tests) |
| reference | impl | `src/McpTasks.Templates/CLAUDE.md` (template, samples, deploy, guides) |
| cloud | impl | `deploy/azure/CLAUDE.md` (Azure Bicep, GitHub Actions, cloud test scripts, setup instructions) |
| conformance | test | `src/McpTasks.Conformance/CLAUDE.md` |
| tests | test | `tests/CLAUDE.md` |
| system-tests | test | `tests/McpTasks.SystemTests/CLAUDE.md` |

## Rules

- **One owner per contract.** Only the owning module changes its `Contracts/`, its spec, and (for
  hosting) `PublicAPI.*.txt`. Need a change elsewhere → `contract-change` skill → a file in
  `docs/change-requests/`.
- **Tests are black-box.** Test modules cannot read implementation under `src/` or `samples/`;
  they work from specs and contracts (`spec-to-tests` skill). Implementation modules do not write
  tests (`implement-requirement` skill).
- **Spec and code change together.** Behaviour not in the spec does not exist.
- **Both providers or neither** for anything touching the thirteen dialect statements.
- **Keep it small.** The design has no mechanism that only repeats a guarantee. Do not add extension
  points, caches, retries or abstractions the spec does not ask for (`docs/decisions/`).

## Build and test

```bash
dotnet build                                    # warnings are errors
powershell -File eng/test-fast.ps1              # DEFAULT: fast subset, about 9 min (needs Docker)
dotnet test --project <test project> --filter-trait "Req=STO-011"   # tests for one requirement
dotnet test --filter-not-trait "Category=System"   # FULL run: ask the user first
```

**Test runs.** Use the fast subset (core unit tests, all PostgreSQL provider tests, SQL Server
conformance, the system-test harness unit tests, the authenticated-sample tests with a local issuer), plus filtered runs of the tests for what changed. A full run (every test project
together, the whole SQL Server project, system or load tests) needs the user's approval; ask only
when it is certainly needed. Subagents never start one: they report that it is needed.

**Scripts.** Scripts the project depends on are committed: `eng/` (test runs), `deploy/` (Compose
helpers), `.claude/hooks/`. `eng/azure/`, `eng/test-azure-fast.ps1` and `.github/` belong to the `cloud` module (Azure tiers; nothing runs
against Azure unless the user sets it up: `deploy/azure/SETUP.md`). `eng/inspector-e2e/` is an optional end-to-end test through the MCP
Inspector (own README; not part of the build or the fast subset; never run it unasked). Any other helper script (one-off, analysis, probes, local runs) goes in
the single root folder `local-scripts/`, which is gitignored. Do not scatter scripts elsewhere.

Path-scoped conventions load automatically from `.claude/rules/` (C#, contracts, SQL, tests, specs).
