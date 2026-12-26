# Cloud module (`cloud`)

Azure and CI as code: Bicep templates, GitHub Actions workflows, the scripts they call, the cost guard,
and the Azure guide for developers (`SETUP.md`). Nothing here is run against a real account by agents;
it is validated locally.

## Read for a task
- The requirement IDs `CLD-*` in `docs/specs/cloud.md`: they are what gets implemented and verified.
- Local fast and full test logic to mirror: `eng/test-fast.ps1`, `CLAUDE.md` (Build and test).
- Compose topology and sample server settings the Azure deployment must match: `deploy/compose/README.md`,
  `samples/McpTasks.Sample.Server/README.md` (configuration surface, including
  `Sample__DataProtection__KeyVaultKeyId` and `Sample__DataProtection__ManagedIdentityClientId`).
- Probes, drain window, scale-in rule: `docs/architecture/11-packaging-and-deployment.md`.

## Contracts
- **Owns:** the environment variables the cloud test scripts pass to the test projects (listed in
  `docs/specs/cloud.md`; for the Azure-only broker tier `MCPTASKS_SERVICEBUS_NAMESPACE`, CLD-070), the tag names, the resource naming, and the workflow names.
- **Uses:** the external-database contract of the SQL Server tests (`MCPTASKS_SQLSERVER_*`, owned by `tests` and
  `conformance`), the sample server's configuration (owned by `reference`).

## Must never break
- Every resource is created by code, carries the tags `purpose`, `run-id`, `expires`, `owner`, and lives in the
  run's resource group so that deleting the group removes everything.
- No secret in a file. Federated credentials (OIDC) only; database passwords generated per run.
- **The key ring is always protected by Key Vault in Azure runs** (CLD-040 to CLD-044): the hosting deployment
  creates the per-run vault, key and managed identity, the app and the `migrate` job always get the two
  `Sample__DataProtection__*` settings, and `Test-KeyRingProtected.ps1` verifies it after migrate and after the
  app is up. Purge protection is off on the CI vault on purpose (teardown purges it; `Invoke-AzureDown.ps1`,
  `Test-AzureClean.ps1` and the sweeper treat a soft-deleted vault as not clean). The CI identity may write role
  assignments only with the ABAC condition of `Initialize-AzureCi.ps1` (one built-in role, service principals
  only); never Owner, User Access Administrator or a broader grant.
- **On-demand developer environment** (`Start-AzureEnv.ps1`, `Stop-AzureEnv.ps1`, `Show-AzureEnv.ps1`, CLD-045 to CLD-052): run with
  the developer's own `az login`, tagged `purpose=mcptasks-dev`, built by calling the CI scripts (never a copy of their
  logic). `Stop` deletes only a group with the dev tag, its `env-name` and the signed-in owner; never a CI group. The
  password lives only in the gitignored `.secrets/azure-env-<name>.json` and never reaches the console. The sweeper
  deletes expired dev groups only after a 12 h grace period and only in its own subscription.
- **Runtime board** (`Start-AzureEnv.ps1 -WithBoard`, `Show-AzureBoard.ps1`, CLD-060 to CLD-064, SETUP.md section 22): a local
  process on `127.0.0.1` reading the `app` database as the read-only user `mcptasks_board` (the `reference` module's
  `sql/board-readonly-login.sql`, run by `Install-BoardLogin` with SqlClient, no sqlcmd). Password generated, only in the
  secrets file under `board`, never on a command line or in output. State under `.secrets/board-<name>/`; Stop stops the
  board before it drops. No Azure resource, no cost change.
- **Image of the hosting profile** (CLD-056): without `-Image` the developer environment creates a per-run Basic Azure
  Container Registry (`modules/container-registry.bicep`, admin user off, name `Get-RegistryName`) with the SQL server,
  builds the image with `az acr build` from a staged context (`New-EnvBuildContext`: only what the Dockerfile copies,
  never the repository root with `.secrets/`) and the managed identity pulls with the AcrPull role at registry scope
  (`modules/registry-pull.bicep`; `registries` with `identity`, never a password). `-Image` creates no registry. The CI
  never sets `deployRegistry`; its workflows and GHCR path stay as they are. The registry is in the group, so Stop needs
  no extra step.
- **Deployment record** (CLD-057): the subscription-level deployment `mcptasks-<run id>` outlives the group and pins its
  location. `Invoke-AzureDown.ps1` deletes it after the group is gone (missing is fine), `Test-AzureClean.ps1` reports it,
  Start deletes a leftover one of the same environment name and refuses any other. Never read its outputs (SQL password).
- **Service Bus, opt-in** (CLD-067 to CLD-072, SETUP.md section 23): `modules/service-bus.bicep` (Standard, local
  auth off, queues `work` and `signals` per SBR-008; the `signals` TTL never below PT10M). A deployed server always
  gets its own namespace, never the tests' one, and the test steps never run at the same time (exclusive `leader`
  session). Default off: the CI and the existing tiers never set it. Data roles only (no keys, no connection strings)
  for the test identity and the managed identity. The sample server always runs on SQL Server; with a namespace it
  runs with the broker. The broker tier runs only through `Invoke-AzureTier.ps1` with the developer's own login and
  always drops the environment in `finally`. PostgreSQL never runs in Azure.
- **Monitoring, opt-in** (CLD-077 to CLD-080, SETUP.md section 25): `modules/monitoring.bicep` (workspace-based Application
  Insights, action group, nine log alert rules on `AppMetrics`) and `modules/log-workspace.bicep`. Default off; only the
  parity run turns it on. The connection string is a secure module output wired to the app, never a file value or an
  output of `main.bicep`; `alertEmails` is empty by default and no address is ever committed. A new alert needs a row in
  the rule list, its text in SETUP.md 25.2 and a line in the self-test.
- **Scale to zero profile** (`Start-AzureEnv.ps1 -Profile scale-to-zero`, `modules/storage-queue.bicep`, CLD-084 to CLD-092): opt-in,
  SQL Server only, default `scaleToZero` false. The queue rule (`azureQueue` on the busy marker, identity of the app) and an
  explicit HTTP rule are always on; the `mssql` queued-tasks rule is NEVER present with it (it polls the database every 30 s
  and keeps the serverless database awake), and the script refuses `-EnableQueueScaling`, `-WithBoard`, `-WithMonitoring` and
  `-WithServiceBus`. `maxReplicas` is 1 (Azure cannot choose which replica a scale-in removes; and clearing the marker queue when idle is per
  queue, so with more replicas an idle replica could clear a busy replica's message). The Storage account has shared
  key access off and ONE role, Storage Queue Data Contributor, for the app identity (it sends and clears); no key anywhere. The serving
  container only gets the busy-marker and database-wait settings; the startup probe is 300 s. Still the on-demand developer
  environment, not a production template: tags, expiry and the sweeper apply, everything is in the run's group.
- **Role check** (CLD-058): the object id of the signed-in user is the assignee (`Get-RoleAssigneeCandidates`); advisory only.
- Teardown runs under `always()`; an hourly sweeper catches the rest; a budget guard fails the run above the
  agreed estimate (CLD-017: default 1.00 USD per run).
- The GitHub Environment `azure` has no required reviewers: an `azure` run starts without a person's approval.
  The cost control is the manual start (`workflow_dispatch` only), the cost guard and budget, and the
  least-privilege CI identity. `azure-teardown` has none either; `nuget-publish` keeps its required reviewers.
- Never one database per test class: fixed groups only (at most 4), at most 6 databases per run (1 fast + 4 groups + 1 system).
- PostgreSQL is never used in Azure: no PostgreSQL step in any Azure tier.
- The Azure system stage proves only what the Azure driver runs (LT-L3, CH-15). Never write text that promises
  stop-a-replica, restart-revision, outage or failover scenarios in Azure (CLD-028).
- **Release pipeline** (`release.yml`, `eng/release/**`): nothing is published by an agent or a script run here;
  the only path to nuget.org is a pushed tag, then the approval of the environment `nuget-publish`.
  `workflow_dispatch` never publishes. Versions below `1.0.0-preview.1` are refused; the minimum is one constant
  in `eng/release/ReleaseCommon.ps1`, only ever raised. The release ships five packages (`McpTasks.Durable`,
  `.PostgreSql`, `.SqlServer`, `.AzureServiceBus`, `McpTasks.Conformance`): the one list is
  `$script:PackageIds` in `ReleaseCommon.ps1` (CLD-035); `release.yml` must name the same five. `publish` downloads what `build-test` tested and never
  rebuilds; `id-token: write` only in `publish`, `contents: write` only in `github-release`; no API key anywhere
  (trusted publishing); no repository URL written in a file (the CI passes it); never `pull_request_target`.
- No credential in any file: `pr.yml` job `secret-scan` and `release.yml` validate run `eng/Test-NoSecrets.ps1`.

## Keeping SETUP.md true
- `SETUP.md` is the Azure guide for developers. It starts with a checklist and is checked against the repository by
  `eng/azure/Test-SetupDocs.ps1` (CLD-053, run in `pr.yml` job `script-self-tests`): paths and script names,
  requirement IDs, resource providers, section numbers, and no document may mention the local temporary folder under
  `docs`. The blocks between `<!-- drift:... -->` comments are machine-read: keep their shape.
- Section numbers of SETUP.md are cited elsewhere (19 and "Credentials", 20, 22): never renumber or reuse a number,
  append new sections.
- Instructions for configuring CI, GitHub, GitHub Actions or NuGet publishing do not belong in the repository's
  documentation (user decision); no comment or message may point at such instructions.

## Layout
`deploy/azure/` Bicep (`main.bicep`, `modules/` including `key-vault.bicep`, `container-registry.bicep`, `registry-pull.bicep`, `service-bus.bicep`, `foundation/` budget and role), parameter examples, `SETUP.md` (Azure guide for developers: checklist,
on-demand environment, "Credentials", tests that are not automatic) · `.github/workflows/` (`pr`, `azure`, `azure-sweeper`,
`release`, `auth-tests`: manual only, CLD-055) · `eng/azure/` helper scripts (bootstrap, cost estimate, verify clean, sweeper, `Test-KeyRingProtected.ps1`; the developer
environment `Start-AzureEnv.ps1` / `Stop-AzureEnv.ps1` / `Show-AzureEnv.ps1` with `AzureEnvCommon.ps1`; the tier runner
`Invoke-AzureTier.ps1` (broker); the parity runner `Invoke-AzureParity.ps1` (sqlserver and broker, the same three stages, CLD-073 to CLD-075, SETUP.md section 24); the load measurement runner `Invoke-AzureLoadMeasure.ps1` with `LoadMeasureCommon.ps1` and `Measure-LoadClient.py` (polling and broker cells, caps, always torn down, CLD-081 to CLD-083, SETUP.md section 26); self-test `Test-AzureScripts.ps1`; the drift guard `Test-SetupDocs.ps1`, CLD-053) · `eng/release/` release scripts (`Get-ReleaseVersion`, `Test-Packages`,
`Test-TemplatePackage` (dormant: the template package is deferred), `Wait-NuGetIndex`, `New-ConsumerSmoke`; self-test `Test-ReleaseScripts.ps1`; the release list of five packages is `ReleaseCommon.ps1`, CLD-035) ·
`eng/test-azure-fast.ps1` (the Azure fast tier `-Tier sqlserver`, default; `-Tier broker`; next to `eng/test-fast.ps1`).
Not owned here: `eng/Test-NoSecrets.ps1`, `.gitleaks.toml`, `.githooks/` (repo level).
