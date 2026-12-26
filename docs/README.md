# Documentation map

Load only what the task needs. Start from the question you have.

| If you need… | Read |
|---|---|
| What a module must do (testable requirements) | `specs/<module>.md` — index in [specs/README.md](specs/README.md) |
| What another module exposes to you | [contracts.md](contracts.md), then that module's `Contracts/README.md` |
| Why the design is the way it is | [architecture/README.md](architecture/README.md) (pick one section) |
| Why something is *not* in v1 | [decisions/README.md](decisions/README.md) |
| A timer, limit or default value | [architecture/10-timing-and-defaults.md](architecture/10-timing-and-defaults.md) |
| A race between two operations | [architecture/07-state-machine.md](architecture/07-state-machine.md) |
| What can go wrong and the fix | [architecture/08-failure-modes.md](architecture/08-failure-modes.md) |
| Chaos and load test definitions | [architecture/13-test-matrix.md](architecture/13-test-matrix.md) |
| Something still undecided | [architecture/15-open-questions.md](architecture/15-open-questions.md) |
| To ask another module for a change | [change-requests/README.md](change-requests/README.md) |
| How to run Claude Code sessions in this repo | [working-with-claude.md](working-with-claude.md) |
| Run the tests in Azure (what you need on the Azure side, environments, cost guard) | [../deploy/azure/SETUP.md](../deploy/azure/SETUP.md), requirements in [specs/cloud.md](specs/cloud.md) |
| How do I create and drop my own on-demand Azure environment (SQL Server tests against Azure SQL, optionally the sample on Container Apps) with my own az login? | [../deploy/azure/SETUP.md](../deploy/azure/SETUP.md) section 20; requirements in [specs/cloud.md](specs/cloud.md); scripts `eng/azure/Start-AzureEnv.ps1`, `Stop-AzureEnv.ps1`, `Show-AzureEnv.ps1` |
| Can the sample server run on Azure with no replica and a paused database while idle? (opt-in scale to zero, cost, measured first call) | [../deploy/azure/SETUP.md](../deploy/azure/SETUP.md) section 27, `Start-AzureEnv.ps1 -Profile scale-to-zero`; requirements CLD-084 to CLD-092 in [specs/cloud.md](specs/cloud.md) and REF-043 to REF-051 in [specs/reference.md](specs/reference.md) |
| Where the credentials of an Azure environment live and how to handle them; how commits are kept free of secrets | [../deploy/azure/SETUP.md](../deploy/azure/SETUP.md) section "Credentials", [../CONTRIBUTING.md](../CONTRIBUTING.md) (Credentials), `eng/Test-NoSecrets.ps1`, `.secretscan-allow`, `.gitignore` |
| First steps: a tool, the registration, `migrate`, a call, and what to change before real users | [guides/getting-started.md](guides/getting-started.md) |
| How callers are authenticated (default owner, `OwnerBy`, `OwnerShared`), and how stored requests and their keys are protected (Azure Key Vault) | [guides/authentication.md](guides/authentication.md), [guides/data-protection.md](guides/data-protection.md); the authenticated sample in [../samples/McpTasks.Sample.Authenticated/README.md](../samples/McpTasks.Sample.Authenticated/README.md) |
| Try a real OAuth login by hand in the MCP Inspector (Keycloak, alice and bob, key rotation) | [../eng/inspector-e2e/MANUAL-TESTS.md](../eng/inspector-e2e/MANUAL-TESTS.md) (OAuth section), start with `Start-InspectorEnv.ps1 -Mode manual -WithAuth`; background in [guides/authentication.md](guides/authentication.md) |
| See it work in a real MCP client (optional local tools, also against an Azure environment) | Inspector tests, local and `-Target azure` (manual M1..M13, OAuth A1..A9, automatic run): [../eng/inspector-e2e/README.md](../eng/inspector-e2e/README.md); live runtime board for PostgreSQL and SQL Server / Azure SQL (with its read-only login script): [../samples/McpTasks.RuntimeBoard/README.md](../samples/McpTasks.RuntimeBoard/README.md) (REF-014, REF-034 to REF-036) |
| See the live instances and tasks of an Azure environment (read-only login, board on 127.0.0.1) | [../deploy/azure/SETUP.md](../deploy/azure/SETUP.md) section 22, scripts `eng/azure/Show-AzureBoard.ps1` and `Start-AzureEnv.ps1 -WithBoard` (CLD-060 to CLD-064); the board itself in [../samples/McpTasks.RuntimeBoard/README.md](../samples/McpTasks.RuntimeBoard/README.md) |
| Where each deployment lives and what is written | [../deploy/README.md](../deploy/README.md) (Compose, Azure), [../deploy/compose/README.md](../deploy/compose/README.md) |
| Known issues, limits and what is not built or verified | [known-issues.md](known-issues.md) |
| What to monitor and alert on, and how to export metrics and traces (OTLP, Azure Monitor) | [guides/monitoring.md](guides/monitoring.md) |
| How a tool reports progress, asks the user a question and receives the answer | [guides/getting-started.md](guides/getting-started.md), [guides/input-requests.md](guides/input-requests.md) |
| Server wiring: Data Protection, allowed origins, retries, refusals in the server log | [guides/server-wiring.md](guides/server-wiring.md) |
| User-facing guides (written: getting started, PostgreSQL, SQL Server, authentication, data protection, signal broker, monitoring; the rest planned) | [guides/README.md](guides/README.md) |
| What each published package contains, what changed | [../CHANGELOG.md](../CHANGELOG.md), [../src/NUGET-README.md](../src/NUGET-README.md) |

Precedence when documents disagree: **spec > contract README > architecture > decision**. A
disagreement is a bug: file a change request to the owner of the lower-precedence document.
