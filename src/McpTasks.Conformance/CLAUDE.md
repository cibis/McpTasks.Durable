# Conformance suite (`conformance`) — test module, black-box

A **shipped** xUnit suite that any `IMcpTaskStore` implementation can run, plus cross-instance tests
and Testcontainers fixtures for PostgreSQL and SQL Server. Written from specs and the public API only;
the compiler enforces it (no `InternalsVisibleTo`), the scope guard hides implementation files.

## Read for a task
- Spec: `docs/specs/conformance.md` (CNF-*).
- What the suite asserts: `docs/specs/protocol.md` (wire behaviour), `docs/specs/storage.md`
  (STO-010…015), `docs/specs/execution.md` (EXE-022), `docs/specs/control-plane.md` (CTL-026, CTL-033).
- Wire contract: `src/McpTasks.Durable/Protocol/Contracts/README.md`.
- Public API: `src/McpTasks.Durable/PublicAPI.*.txt`, `Hosting/Contracts/README.md`.
- Races to cover: `docs/architecture/07-state-machine.md`.
- Workflow: `spec-to-tests` skill.

## Contracts
- **Owns:** `Contracts/README.md` — the fixture API consumers implement (abstract store fixture,
  base test classes).
- **Uses:** public API only.

## Layout
`Contracts/` fixture API · `Fixtures/` McpTasks fixture, PostgreSQL and SQL Server containers ·
`Harness/` internal: hosts, wire client, tools, waiting, common test base ·
`Store/` single-instance tests (any store, and McpTasks-only partial classes) ·
`CrossInstance/` two-pipeline tests (any store, and McpTasks-only).

External SQL Server mode (`MCPTASKS_SQLSERVER_CONNECTION`, CNF-011 to CNF-013) is described in
`Contracts/README.md`; container fixtures need Docker.
