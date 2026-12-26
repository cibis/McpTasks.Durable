# Reference module (`reference`)

Everything users copy: the `dotnet new mcp-tasks-server` template (here), the sample server
(`samples/`), Docker Compose (`deploy/compose/`), user guides (`docs/guides/`).

The template package is not packable (`IsPackable=false`) and is not released in 1.0.0-preview.2, which ships five packages without it; it comes with REF-001.

## Read for a task
- Spec: `docs/specs/reference.md` (REF-*).
- Packaging, probes, scale-in rule: `docs/architecture/11-packaging-and-deployment.md`.
- Drain sequence a deployment must support: `docs/architecture/06-flows/6.8-graceful-shutdown.md`.
- Restart budget behind grace-period sizing: `docs/decisions/DD-1-rare-restarts.md`.
- Public API to use: `src/McpTasks.Durable/Hosting/Contracts/README.md`.

## Contracts
- **Owns:** template parameters (`content/mcp-tasks-server/.template.config/template.json`).
- **Uses:** public API only (the template and sample are user code).

## Must never break
- Liveness probe without the database; grace ≥ drain window; one shared Data Protection key ring;
  CPU stays allocated outside requests; scale to zero is allowed only while nothing runs, waits or
  is queued (the sample's opt-in busy marker, REF-046 to REF-051; §11.3).
- Compose offers PostgreSQL and SQL Server.
- The sample server is the system-under-test for `tests/McpTasks.SystemTests`: keep its
  configuration surface stable or file a request to `system-tests`.

## Layout
`content/mcp-tasks-server/` template sources (packed, not compiled) ·
`../../samples/McpTasks.Sample.Server/` · `../../deploy/compose/`.
