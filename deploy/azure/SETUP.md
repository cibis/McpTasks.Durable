# Azure guide for developers: run the tests and the sample in Azure

This guide is for a developer who wants to run tests, or the sample server, in Azure with their own `az login`. The
main path is the on-demand environment (section 20): one command creates it, one command drops it.

Verified against Azure with a developer's own login (Canada East): the on-demand environment (Start, Stop, Show), the
image build in Azure Container Registry, the hosting profile, the key ring check, the Azure fast tier, the SQL Server
provider groups, the system tests LT-L3 and CH-15, the Inspector run and the runtime board. The CI workflows under
`.github/`: the workflows `pr`, `azure` (tiers fast and full) and `release` (rehearsal, publish, verification of the published packages, GitHub release) have run and passed with the OIDC CI identity. The current version, 1.0.0-preview.2, is published to NuGet by that pipeline and ships five packages (`McpTasks.Durable`, `.PostgreSql`, `.SqlServer`, `.AzureServiceBus`,
`McpTasks.Conformance`), all named by the workflows. Facts marked **(verify)** are unverified. Open issues: `docs/known-issues.md`.
Requirements: `docs/specs/cloud.md` (CLD-*).

**This file is checked against the repository.** `powershell -File eng/azure/Test-SetupDocs.ps1` fails when a path,
script name, requirement ID, resource provider or section number named here no longer matches the scripts and templates
(CLD-053). The block between the `<!-- drift:... -->` comments is read by that script: keep its shape.

Section numbers are stable because other files cite them; not every number is used.

## Checklist: every step, in the order to do it

Start from nothing and tick the boxes top to bottom. "Who" says which rights the step needs.

| Done | # | Step (what you need before it) | What it is for | Time | Who | Section |
|---|---|---|---|---|---|---|
| [ ] | 1 | **Once per clone: `git config core.hooksPath .githooks`.** You need: a clone | Credentials never reach a commit | 1 min | Every contributor | 19 |
| [ ] | 2 | **Run the local checks.** You need: PowerShell; the Azure CLI for the Bicep checks | The scripts, templates and this guide agree before anything costs money | 2 min | You | 2 |
| [ ] | 3 | **Choose subscription and region, re-check the prices.** You need: an Azure subscription you may pay for | The cost estimates stay honest | 30 min | You and the subscription owner | 3 |
| [ ] | 4 | **Install the tools, sign in with `az login`, check your rights, register the resource providers.** You need: step 3 | Azure accepts the templates | 10 min | Contributor; `hosting` also needs the right to create role assignments | 3, 20.2 |
| [ ] | 5 | **Add a budget alert that sees your environments.** You need: step 3 and an address for the alerts | Alerts at 50, 80 and 100 percent | 5 min | Subscription owner or Contributor | 9 |
| [ ] | 6 | **Dry run, then create the on-demand environment.** You need: steps 4 and 5 | SQL Server tests against Azure SQL, or the sample on Container Apps | 3 to 15 min | Any developer with the rights of step 4 | 20.3 |
| [ ] | 7 | **Use it:** run the SQL Server tests, the sample or the system scenarios against it. You need: step 6 | The reason for the environment | as long as the tests take | You | 20.4 |
| [ ] | 8 | **Optional: open the runtime board** (`-WithBoard`). You need: a `hosting` environment | Live view of replicas and tasks on your machine | 1 min | You | 22 |
| [ ] | 9 | **Drop the environment and verify that nothing billable is left.** You need: step 6 | Nothing keeps billing | 5 to 30 min | The developer who created it | 20.6, 12 |
| [ ] | 10 | **Read which tests are not automatic** and run them when your change needs them | No false sense of safety | 10 min | You | 21 |
| [ ] | 11 | **When your change touches the signal broker, the storage contract or the control plane: run the `broker` tier** (`Invoke-AzureTier.ps1`, created and dropped in one command). You need: step 4 plus the provider `Microsoft.ServiceBus` | The Service Bus broker is tested only in Azure | 15 to 45 min | Contributor and the right to create role assignments | 23 |
| [ ] | 12 | **Optional, before a release or after a broad change: the parity run, once per setup** (`Invoke-AzureParity.ps1 -Tier sqlserver`, then `-Tier broker`; each created and dropped in one command). You need: step 4, Node and the installed inspector tools; for `broker` also the rights of step 11 | The same fast, full and inspector stages on Azure SQL with and without the broker, side by side. Both setups (Azure SQL polling, and Azure SQL with the Service Bus broker) pass the same fast, full and inspector stages on Azure on the current code. | about 1.5 to 2.5 h each | Contributor; `broker` also the right to create role assignments | 24 |
| [ ] | 13 | **Optional: monitoring and alerts for a `hosting` environment** (`-WithMonitoring -AlertEmails <your address>`; on by itself in the parity run). You need: step 4 plus the provider `Microsoft.Insights` | Metrics and traces in Application Insights, nine alert rules | 5 min | Contributor | 25 |
| [ ] | 14 | **Optional: the load measurement of polling mode and broker mode** (`Invoke-AzureLoadMeasure.ps1`, unattended, created and dropped in one command). You need: the rights of step 11 and Python 3 | Latency, database load, CPU and memory and Service Bus use of both modes at idle and under load, with the cost of the run | about 1.5 h | Contributor and the right to create role assignments | 26 |

| [ ] | 15 | **Optional: the scale-to-zero profile** (`Start-AzureEnv.ps1 -Profile scale-to-zero`): the sample server at zero replicas and a database that pauses while nothing happens. You need: the rights of step 11 and the provider `Microsoft.Storage` | An environment that costs almost nothing while idle, and the pattern to copy into your own server | 10 to 20 min to create | Contributor and the right to create role assignments | 27 |

Troubleshooting is section 16 (general) and section 20.8 (the on-demand environment).

## 1. What the files already do, and what needs a person

| Step | Files do it | A person must |
|---|---|---|
| Infrastructure as code: resource group, SQL server, databases, Container Apps, **a Key Vault with one key and a managed identity (`hosting`: the key ring is always wrapped with it)**, budget | `deploy/azure/**` | Nothing, once the steps of the checklist are done |
| **On-demand environment for a developer** (own `az login`): create, use, show, drop | `eng/azure/Start-AzureEnv.ps1`, `Stop-AzureEnv.ps1`, `Show-AzureEnv.ps1`, `AzureEnvCommon.ps1` | Section 20 (`hosting` builds the image in Azure by default: 20.11): choose region and subscription, register providers, hold the roles, run the two commands, **drop it when done**, add your own budget alert |
| Subscription, region, provider registration | | Choose subscription and region; re-check prices; register the providers (section 3) |
| Budget | `deploy/azure/foundation/budget.bicep` | Deploy it once with your own alert address (section 9) |
| Key ring protection check and Key Vault teardown (purge of the soft-deleted vault) | `eng/azure/Test-KeyRingProtected.ps1`, `Invoke-AzureDown.ps1`, `Test-AzureClean.ps1` | Run the key ring check when you want proof (section 20.4) |
| Run, verify, remove | The scripts of `eng/azure/`, `Test-AzureClean.ps1`, the sweeper (section 20.9) | Start and stop your environment and check the bill the next day (sections 12 and 20) |
| Test fixtures for an external database, `azure-groups.json`, `[Trait("Server","Own")]` | Written by the `tests` and `conformance` modules; present in the repository | Check them locally before you use Azure (section 2) |
| System tests on Azure (`MCPTASKS_SYSTEM_TARGET=azure`) | `tests/McpTasks.SystemTests` runs LT-L3 and CH-15 against a `hosting` environment | Start them by hand (section 20.4, which also says what they prove and what not) |
| Credentials: none stored in files | `eng/Test-NoSecrets.ps1`, `.githooks/pre-commit`, `.gitleaks.toml`, `.gitignore` rules | Section 19: enable the git hook, keep real values in gitignored files or a credential store, rotate on any leak |
| This document stays true | `eng/azure/Test-SetupDocs.ps1` (CLD-053) | Nothing; when it fails, fix this file |
| Tests that are not automatic | Nothing | Section 21 lists them with the local commands |
| **Broker tier** (opt-in, off in every other path): a Standard Service Bus namespace with its data roles, the test runs, the teardown | `deploy/azure/modules/service-bus.bicep`, `eng/azure/Invoke-AzureTier.ps1`, `eng/test-azure-fast.ps1 -Tier broker` | Register the provider, hold the rights, run the tier by hand (section 23) |

## 2. Before you use Azure: the test contracts and the local checks

The Azure test runs call test projects that are not owned by this module (contract in CLD-025):

- With `MCPTASKS_SQLSERVER_CONNECTION` set, the SQL Server conformance fixture and the provider test fixtures
  start no container and never create or drop databases.
- Tests that need their own server carry `[Trait("Server","Own")]`.
- `tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json` exists:
  `{"groups":[{"name":"g1","classes":["Fully.Qualified.ClassName"]}],"ownServer":["Fully.Qualified.ClassName"]}`.

All three exist in the repository (the file has four groups and two `ownServer` classes). Check the file
locally (no Azure): `powershell -File eng/azure/New-GroupMatrix.ps1`. It prints the group matrix or fails with the
reason.

Run the local checks any time (about a minute, no Azure, no network):

```powershell
powershell -File eng/azure/Test-AzureScripts.ps1      # scripts, templates and role definition, scan of the module's files
powershell -File eng/azure/Test-SetupDocs.ps1         # this document against the repository (CLD-053)
powershell -File eng/Test-NoSecrets.ps1 -SelfTest; powershell -File eng/Test-NoSecrets.ps1   # the credential scanner
```

## 3. Prerequisites (Azure side)

**You need before this step:** a credit card or agreement behind an Azure subscription, and the right to use it.
Do these first, in this order; they cost nothing.

1. **An Azure subscription** you may pay for. Prefer one that holds only development and test resources.
2. **A region.** No region is fixed for this project: every script takes it as a parameter. Canada East works; a
   subscription can be refused Azure SQL provisioning in a region (`RegionDoesNotAllowProvisioning`, for example in
   Canada Central), so check your region first. Choose a region where Azure SQL Database and
   Container Apps are available. Prices in `deploy/azure/prices.json` are list prices for US East.
   Re-read them for your region (Retail Prices API, `https://prices.azure.com/api/retail/prices`, filter by
   `armRegionName` and `serviceName`), edit `prices.json` (the Azure SQL DTU prices per day for S0 to S3, Container
   Apps vCPU, memory and environment, Key Vault operations, the container registry), and re-run
   `Test-AzureScripts.ps1`. The hourly numbers quoted in this file (0.0403 and 0.1886 USD per hour of a developer
   environment) are re-derived with `Start-AzureEnv.ps1 -DryRun`.
3. **Resource providers** (a one-time step per subscription; Contributor is enough):
   <!-- drift:providers:start -->
   ```powershell
   az login
   az account set --subscription <subscription-id>
   foreach ($ns in 'Microsoft.App','Microsoft.Sql','Microsoft.OperationalInsights','Microsoft.Consumption','Microsoft.KeyVault','Microsoft.ManagedIdentity','Microsoft.ContainerRegistry','Microsoft.ServiceBus','Microsoft.Insights','Microsoft.Storage') { az provider register --namespace $ns }
   az provider show --namespace Microsoft.App --query registrationState --output tsv   # Registered
   ```
   <!-- drift:providers:end -->
   `Microsoft.Resources` and `Microsoft.Authorization` are built in: nothing to register. Registration is
   asynchronous: wait until `az provider show --namespace <name> --query registrationState --output tsv` says
   `Registered`. The `database` profile needs only `Microsoft.Sql`; `Microsoft.Consumption` is for the budget
   (section 9); `Microsoft.ContainerRegistry` is used only when the sample image is built in Azure (section 20);
   `Microsoft.ServiceBus` only by the broker tier (section 23); `Microsoft.Insights` only by the optional
   monitoring module (section 25); `Microsoft.Storage` only by the opt-in scale-to-zero profile
   (`Start-AzureEnv.ps1 -Profile scale-to-zero`, the account of its busy marker).
4. **Tools** on your machine: Azure CLI 2.60 or later with Bicep (`az bicep install`) **(verify the minimum)**,
   PowerShell 5.1 or 7, the .NET SDK from `global.json`, Docker (for the local tests).
5. **Rights.** **Contributor** on the subscription is enough for the `database` profile. The `hosting` profile
   also creates role assignments, which needs for example **Owner** or **User Access Administrator** (section 20.2);
   so does `-WithServiceBus` (the Service Bus data roles are Azure role assignments, section 23).

## 9. The budget

**You need before this section:** the subscription of section 3 and an address for the alerts. Do it before the first
`Start-AzureEnv.ps1` (section 20.7).

`deploy/azure/foundation/budget.bicep` is a monthly budget (default amount 20) that alerts at 50, 80 and 100 percent
of **actual** cost of resources tagged with one of the values of the parameter `purposes` (default `mcptasks-ci` and
`mcptasks-dev`; your developer environments carry `purpose=mcptasks-dev`). It alerts; it does not stop anything. It sees
only the subscription it is deployed in. Deploy it for your developer environments with your own parameter file:

```powershell
Copy-Item deploy/azure/foundation/budget.parameters.example.json budget.parameters.json   # fill the placeholders; do not commit
# add to the parameters of that file:
#   "purposes":   { "value": [ "mcptasks-dev" ] },
#   "budgetName": { "value": "mcptasks-dev" }
az deployment sub create --name mcptasks-budget --location <region> `
  --template-file deploy/azure/foundation/budget.bicep --parameters '@budget.parameters.json'
```

Or add the budget by hand (Portal, Cost Management, Budgets, filter *Tag* `purpose = mcptasks-dev`). Creating a budget
needs Contributor or Cost Management Contributor on the subscription **(verify)**.

Cost data arrives hours late, so also check Cost Management the day after your first environment (section 12). A
tag filter only covers resources that carry the tag; every resource of an environment does.

## 11. Manual steps from your machine (optional)

The on-demand environment of section 20 is the normal way. The single scripts underneath it can also be run one by one
(they default to the tag `purpose=mcptasks-ci`):

```powershell
az login
az account set --subscription <subscription-id>
$run = 'try1'
./eng/azure/Invoke-AzureUp.ps1 -RunId $run -Location <region> -Owner <you> -ExpiresHours 3 -RunnerIp <your public IPv4>
./eng/azure/New-RunDatabase.ps1 -RunId $run -Phase try -Names try -Sku S1 -RunnerIp <your public IPv4>
./eng/test-azure-fast.ps1            # MCPTASKS_SQLSERVER_CONNECTION is now set in this shell
./eng/azure/Remove-RunDatabase.ps1 -RunId $run -Names try
./eng/azure/Invoke-AzureDown.ps1 -RunId $run
```

`Invoke-AzureUp.ps1 ... -DryRun` and `Invoke-AzureDown.ps1 ... -DryRun` print the `az` commands only. Your account
needs Contributor on the subscription for these.

## 12. Verify that nothing billable is left

After you drop an environment (and after any run that failed halfway):

```powershell
./eng/azure/Test-AzureClean.ps1 -RunId <run id>        # exit 0 = clean; the run ID of an environment is dev-<name>
az group list --tag purpose=mcptasks-dev --query "[].{name:name,expires:tags.expires}" --output table   # none of yours
az group list --tag purpose=mcptasks-ci --query "[].{name:name,expires:tags.expires}" --output table    # none of yours
az resource list --tag purpose=mcptasks-dev --output table                                              # none of yours
az sql server list --query "[].name" --output tsv                                                       # none of yours
az keyvault list --query "[?starts_with(name,'kv-mt-')].name" --output tsv                              # none of yours
az keyvault list-deleted --resource-type vault --query "[?starts_with(name,'kv-mt-')].name" --output tsv   # none of yours: soft-deleted vaults must be purged
az keyvault purge --name <kv-mt-... from the line above> --location <region>                            # if one of yours is left (needs purge protection OFF, which these vaults have)
az deployment sub list --query "[?starts_with(name,'mcptasks-')].name" --output tsv                    # records cost nothing; see section 20.8
```

Next day: Azure portal, Cost Management, Cost analysis, filter *Tag* `purpose = mcptasks-dev`; compare with the
estimate. If a group is left, `./eng/azure/Remove-ExpiredRuns.ps1 -DryRun` shows whether the sweeper would take it
(section 20.9), or delete it: `az group delete --name rg-mcptasks-<run id> --yes`.

## 14. Calling the deployed sample server (trials)

The server has **no authentication** and trusts `X-Sample-Owner`; only the IP ranges you allowed can reach it.
Headers and bodies: `samples/McpTasks.Sample.Server/README.md`.

```powershell
$base = '<app base URL, https://...>'
$h = @{ 'Content-Type'='application/json'; Accept='application/json, text/event-stream'; 'MCP-Protocol-Version'='2026-07-28'; 'Mcp-Method'='tools/call'; 'Mcp-Name'='work'; 'X-Sample-Owner'='trial' }
$body = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"work","arguments":{"marker":"t1","minSeconds":60,"maxSeconds":90},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"trial","version":"1"},"io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.modelcontextprotocol/tasks":{}}}}}}'
Invoke-RestMethod -Method Post -Uri "$base/mcp" -Headers $h -Body $body        # returns the task; poll tasks/get with its taskId
```

## 16. Troubleshooting

General Azure problems. Problems of the on-demand environment are in section 20.8, of the runtime board in 22.3.

| Symptom | Likely cause and action |
|---|---|
| `AuthorizationFailed` in a deployment | Your account lacks an action; the message names it. Check your roles (section 20.2) |
| `MissingSubscriptionRegistration` | Register the provider (section 3). |
| `InvalidTemplateDeployment ... ipSecurityRestrictions` or refuses an empty list | `-AllowedIpRanges` is required for the hosting deployment: the sample has no authentication. |
| `Cannot open server ... client with IP address ... is not allowed` | The firewall rule for your address is missing: `New-RunDatabase.ps1` adds it; run it first, or add a rule (section 20.8). In the CI jobs a hosted runner may leave through several addresses: `Open-RunnerFirewall.ps1` (CLD-065) adds one rule `runner-<phase>-<n>` per refused address and lists them in the job summary. |
| Conformance runs but starts Docker, or `SQL Server container` appears | `MCPTASKS_SQLSERVER_CONNECTION` is unset or the fixtures do not implement the contract (section 2). |
| `New-GroupMatrix.ps1` fails | `azure-groups.json` missing, empty group, duplicate class, or more than 4 groups (1 fast + 4 groups + 1 system database = the cap of 6 per run). |
| `Invoke-AzureDown.ps1` fails with a list | A resource remained after the retries. Delete the group by hand (section 12). |
| `migrate` fails | The job log is in Log Analytics (`ContainerAppConsoleLogs_CL`, filter `ContainerJobName_s == 'caj-migrate'`); `az containerapp job execution list --name caj-migrate --resource-group <group> --output table` lists the runs. With a `Forbidden` or `AuthorizationFailed` from Key Vault: the role assignment of the identity on the key has not reached the vault yet (can take minutes **(verify)**; `Invoke-AzureMigrate.ps1` repeats once after 90 s). |
| `Test-KeyRingProtected.ps1` fails | The key ring rows are not wrapped: the app or job runs without `Sample__DataProtection__KeyVaultKeyId` (check the revision's environment), or the sample server image does not contain the Key Vault option (REF-026). If the rows are wrapped but the check fails, compare the XML (not in the log; query `mcp_server.data_protection_keys`) with the markers in the script header. |
| `Invoke-AzureDown.ps1` says `soft-deleted key vault` | The vault was deleted with the group but not purged: you lack the purge action, or the vault has purge protection on. Purge by hand (section 12). A vault with purge protection cannot be purged until its retention ends (7 days). |
| `AuthorizationFailed` on `roleAssignments/write` | The hosting deployment creates role assignments: Contributor is not enough (section 20.2). |
| Replicas restart, `/health/ready` 503 | The schema is missing (run `migrate` first), or the SQL firewall rejects the app. The hosting deployment passes `-AllowAzureServices` (the `0.0.0.0` rule) so the Container Apps can reach the server; without it they cannot. A narrower rule for the environment's static IP (`az containerapp env show --query properties.staticIp`) is a possible later hardening **(verify)**. |
| `Test-SetupDocs.ps1` fails | This document and the repository disagree (a path, script, provider, requirement ID or section number). The message names it; fix `deploy/azure/SETUP.md` (CLD-053) |
| The secret scan reports a finding | `Test-NoSecrets.ps1` names file, line and rule (never the value): remove it and **rotate first** if it was real (section 19) |
| The commit hook does not run | `git config core.hooksPath .githooks` once per clone (section 19) |

## 17. Security

- **The sample server must not be exposed publicly.** It has no authentication and trusts `X-Sample-Owner`
  (`Sample__TrustOwnerHeader=true` in the deployment, REF-009). The ingress has `ipSecurityRestrictions` from
  `allowedIpRanges`, the template refuses to deploy with an empty list, and `Start-AzureEnv.ps1` allows only your own
  address by default. Do not widen it more than you need, and drop the environment when you are done.
- **Sign in with `az login`.** The developer path needs no client secret, no certificate and no stored password of
  yours.
- **SQL password.** One 32-character password per environment, generated by `Invoke-AzureUp.ps1`, passed to `az` in a
  temporary file that is deleted, never printed. It is saved in your gitignored secrets file (section 20.4) and kept in
  the deployment record of the environment (`az deployment sub show`, output `sqlAdminPassword`), which later steps read
  back. So it is visible to anyone who can read deployments of the subscription, but it opens only that environment's
  server, whose firewall admits only the allowed addresses, and it is worthless once the group is deleted. The Key Vault
  holds no secret (it holds the key that wraps the Data Protection key ring, section 19), so the SQL password is not
  moved into it.
- **Firewall.** The "allow Azure services" rule is off by default (`allowAzureServices`) and on only in the hosting
  deployment, where the Container Apps must reach the server (it admits any Azure service, behind the password, for the
  life of the environment). Otherwise the server is open only to the addresses that were added. When you run the single
  scripts by hand, add `-AllowAzureServices` to every `Invoke-AzureUp.ps1 ... -DeployHosting` call.
- **No secrets in files.** `Test-AzureScripts.ps1` scans the files of this module for GUIDs, addresses, machine
  paths and tokens. Keep your own parameter files (with the budget address, subscription) out of Git.

## 19. Credentials

No credential is kept in this repository or in a script. Ignore rules in `.gitignore`, the scanner
`eng/Test-NoSecrets.ps1` (also the pre-commit hook; enable it once per clone with
`git config core.hooksPath .githooks`) and the gitleaks configuration `.gitleaks.toml` keep it that way.
`CONTRIBUTING.md` (Credentials) tells contributors what to do; this section lists the credentials of the Azure and
local development paths, where they live, and how to rotate them.

| Service | Credential | Where it lives | Lifetime | Rotation or revocation | Who can read it |
|---|---|---|---|---|---|
| Azure (developer) | `az login` tokens | The Azure CLI token cache in your profile folder (`.azure`), outside the repository and ignored by the git rules | Refresh token for weeks | `az logout`; revoke sessions in Entra | The OS user |
| Azure (developer environment) | Local secrets file: server name, admin login, SQL administrator password, connection strings (and the board password) | `.secrets/azure-env-<name>.json`, gitignored, restricted to your account (section 20.4) | Until `Stop-AzureEnv.ps1` removes it | Drop the environment; nothing is reused | The OS user |
| Azure (per environment) | SQL administrator password, 32 random characters | Generated by `Invoke-AzureUp.ps1`, passed in a temporary file; kept in the deployment record so later steps can read it, in the secrets file, and in Container Apps secrets | **Only while that server exists** | Delete the group (`Stop-AzureEnv.ps1`, `Invoke-AzureDown.ps1`) | Principals that can read deployments of the subscription, and the OS user who holds the file |
| Azure (per environment, `hosting`) | Key ring wrapping key: one RSA 2048 key `dataprotection` (wrap and unwrap only) in the environment's Key Vault. It protects the Data Protection key ring stored in the task database (the key that protects the encrypted queued requests). The private key never leaves Key Vault | Key Vault `kv-mt-<hash of the run id>` (Standard, software-protected, RBAC, soft delete on, purge protection off) in the environment's group; the app and the `migrate` job reach it as the user-assigned managed identity `id-mcptasks-app` with the role "Key Vault Crypto Service Encryption User" on this one key; no secret, no password, no access policy | The environment; then deleted and purged | Drop the environment (it purges the vault; section 12); nothing is reused; disabling the key makes the ring unreadable | Principals with data-plane rights on the key (only the identity), and subscription administrators through Azure RBAC; the key material itself: nobody |
| Azure (future) | Application to database | Today the sample uses the environment's admin password on an ephemeral database. Future option: Microsoft Entra ID authentication with a managed identity instead of a password | n/a | n/a | n/a |
| Local development | Docker Compose database passwords | Throwaway defaults in `deploy/compose/`, bound to 127.0.0.1; your own values in the gitignored `.env` or `.secrets/` | Local only | Edit the file, recreate the containers | The OS user |
| Local development | Keycloak administrator password and the test users of the Compose profile `auth` (local only, never part of Azure) | Throwaway defaults in `deploy/compose/` and `deploy/compose/auth/`; override with the environment variable named in the Compose README, in your gitignored `.env` | Local only (`docker compose down --volumes`) | Recreate the containers | The OS user |
| Local development | MCP Inspector tokens | The gitignored `.state/` folder only | A session | Delete the folder | The OS user |
| Claude Code sessions | None must be given | Never paste a secret into a prompt or a file; agents are told to use placeholders; local settings files (`settings.local.json`) stay out of Git | n/a | If one was pasted, treat it as leaked (below) | n/a |

### Practices applied

- **Azure.** Developers use `az login`. The SQL password is per environment and dies with it. The key ring of the
  sample server is wrapped with a per-environment Key Vault key (below).
- **Local.** Real values go to the gitignored `.env` or `.secrets/`; examples in the repository contain
  placeholders only.

### Key Vault for the key ring (Azure runs, CLD-040 to CLD-044)

Decision: in Azure the Data Protection key ring (stored in the task database, `mcp_server.data_protection_keys`)
is always protected with an Azure Key Vault key. The sample server reads `Sample__DataProtection__KeyVaultKeyId`
(the key URI without a version) and `Sample__DataProtection__ManagedIdentityClientId`; the deployment sets both
on the app and on the `migrate` job (which creates the first key). Authentication is the user-assigned managed
identity: no secret exists. What the code does and why:

| Choice | Value | Reason |
|---|---|---|
| SKU | Standard, software-protected RSA 2048 key | No HSM cost; Standard keys have no monthly fee, only 0.03 USD per 10 000 operations (list price), counted as 0.03 USD in the estimate. A soft-deleted vault is not billed |
| Authorization | Azure RBAC, no access policies | One model to audit; roles are scoped |
| Key operations | `wrapKey` and `unwrapKey` only | The key can do nothing else |
| Identity | One user-assigned managed identity for the app and the job | The role assignment exists before the first replica starts; both share it |
| Role | Built-in "Key Vault Crypto Service Encryption User" (get, wrap, unwrap) | The narrowest built-in role that lets the key ring wrap and unwrap |
| Role scope | The key, not the vault | Per-key RBAC scope for the data plane is supported; it keeps the identity off any future second key in the vault. The `hosting` profile deploys it and the identity wraps the key ring with it |
| Soft delete | On (mandatory), 7 days | Cannot be turned off |
| Purge protection | **Off, on purpose** | The vault is ephemeral; teardown must purge it (`az keyvault purge`), or the soft-deleted vault would stay for the retention period. **Production: turn purge protection on** (it cannot be undone) |
| Network | Public access enabled | The container app has no fixed outbound address; only the app and the job use the vault, through identity and RBAC. **Production: a private endpoint, public network access disabled** |
| Contents | The one key | No secret, no certificate |

**Production guidance (not done by these templates):**

- **Purge protection on**, soft delete retention 90 days, and a resource lock on the vault.
- **Private endpoint** and public network access disabled; the app in a virtual network that reaches it.
- **A separate vault** for the key ring, not shared with other workloads; separate vaults per environment.
- **Rotation.** Rotate the key in Key Vault (a new version, rotation policy). Keys already in the ring keep the
  key version they were wrapped with (the stored XML names it), so keep older versions enabled until those ring
  keys have expired; the Data Protection system creates new ring keys (wrapped with the current version) as they
  expire. Rotating the ring itself is a Data Protection matter (key lifetime, 90 days by default).
- **Backup and recovery.** The wrapped ring lives in the database and is useless without the Key Vault key: back up
  the key (`az keyvault key backup`) or rely on soft delete and purge protection; losing the key means losing the
  ring, which means losing the ability to decrypt queued requests stored with it. Test the restore.
- **Access.** Only the application's identity gets the wrap/unwrap role; people get no data-plane role on the key. Alert on key
  operations by other principals (Key Vault diagnostic logs to Log Analytics).

### If a credential leaks

1. **Revoke or rotate it first** (the table says where): a leaked token is compromised the moment it is pushed or
   pasted, whatever you do to the repository afterwards. For an environment: drop it.
2. **Then remove it** from the files. Rewriting history (`git filter-repo`) is a clean-up, **it does not un-leak**:
   clones, forks and caches may keep a copy.
3. **Then check the logs**: Azure (Activity log of the subscription, sign-in logs in Entra). Look for use you do not
   recognise between the leak and the revocation.
4. Record what happened, and add a scanner rule if the pattern was not caught.

## 20. On-demand environment (for developers)

Requirements: `docs/specs/cloud.md` CLD-045 to CLD-052. **What is verified** (against Azure, Canada East):
`Start-AzureEnv.ps1`, `Stop-AzureEnv.ps1` and `Show-AzureEnv.ps1`, the `hosting` profile
with the image built in Azure (20.11), the key ring check `eng/azure/Test-KeyRingProtected.ps1` (passes on a real ring),
the Azure fast tier, the SQL Server provider test groups, the system tests LT-L3 and CH-15 and the runtime board
(section 22). **Verified on GitHub:** the workflows `pr`, `azure` (tiers fast and full, hosted runner) and `release` (rehearsal, publish, verification of the published packages, GitHub release) have run and passed, with the OIDC CI identity; 1.0.0-preview.2 is published to NuGet by the `release` workflow. **Not verified:** the Azure system-scenario stage (AZURE_STAGE2) has not run, and the sweeper workflow of 20.9 is unverified **(verify)**. The
sample outputs below are composed from the scripts' messages, not captured transcripts; command sequences marked
**(verify)** are unverified in the form written here, and so is any other fact marked so.
`-DryRun` prints every `az` command and runs none.

You run it with **your own `az login`**. Two commands, from the repository root:

```powershell
.\eng\azure\Start-AzureEnv.ps1 -Name dev1        # create (asks before it creates anything)
.\eng\azure\Stop-AzureEnv.ps1  -Name dev1        # drop everything again (asks before it deletes anything)
```

`.\eng\azure\Show-AzureEnv.ps1` lists your environments. All three run in Windows PowerShell 5.1 and PowerShell 7. They
are thin: they call the single scripts (`Invoke-AzureUp`, `New-RunDatabase`, `Invoke-AzureMigrate`, `Wait-AzureApp`,
`Invoke-AzureDown`, `Test-AzureClean`) and the same Bicep templates.

### 20.1 What you get

| | Profile `database` (default) | Profile `hosting` |
|---|---|---|
| Purpose | Run the SQL Server test suites (conformance, provider tests) against Azure SQL | Everything of `database`, plus the sample server running in Azure |
| Creates | Resource group `rg-mcptasks-dev-<name>`, an Azure SQL logical server `sql-mcptasks-dev-<name>` (TLS 1.2, a firewall rule for your public IPv4), the databases `db1` to `dbN` (DTU, default S1) | Also: the database `app` (for the sample server, never reset by tests), a Log Analytics workspace, a Container Apps environment, the sample server (2 replicas), the `migrate` job (run once), a Key Vault with one RSA key and a user-assigned managed identity that wraps the Data Protection key ring; **without `-Image` also a Basic Azure Container Registry** that holds the image built in Azure (section 20.11) |
| Estimated cost per hour (1 database, S1) | **0.0403 USD** | **0.1886 USD** with `-Image` (two S1 databases 0.0806 + sample server 0.108; the Consumption-only Container Apps environment has no fee of its own); **0.1956 USD** with the registry (adds 1/24 of its day) |
| Estimated cost for the default expiry of 8 h | **0.3226 USD** | **1.5414 USD** with `-Image` (includes the migrate job and a generous 0.03 USD of Key Vault operations); **1.7084 USD** with the registry (adds one whole day of the registry, 0.167 USD) |
| Each further database | S0 0.0202, S1 0.0403, S2 0.1008 USD per hour | the same |
| Left running for 24 hours | about 0.97 USD | about 4.53 USD with `-Image`, about 4.69 USD with the registry |

These are **list prices** from `deploy/azure/prices.json` (region US East, **re-read them for your region**:
section 3), computed by `Get-RunCostEstimate.ps1`: databases per started hour, each separately; Container Apps per second
of active vCPU and memory; the environment per started hour. They are an estimate, not a bill: Log Analytics ingestion,
network egress and storage beyond the included size are not counted, and your agreement may differ.

**What it does not contain:** no PostgreSQL, no authentication of the sample server (it trusts the header
`X-Sample-Owner`; only the IP range you allow reaches it, section 20.4), no private networking, no purge protection on the
vault (teardown must purge it), no backup beyond the default of Azure SQL, no load-test client, no budget
of its own (the budget of section 9 counts `purpose=mcptasks-dev` in the subscription where it is deployed), no automatic
deletion in time (section 20.9), and not the authenticated sample or Keycloak: those run only locally (section 21). It is for development and trials, never for data you care about.

### 20.2 Before you start

| Check | Command (read-only) | What you need |
|---|---|---|
| Azure CLI installed | `az version` | 2.60 or newer **(verify the minimum)**; install: <https://learn.microsoft.com/cli/azure/install-azure-cli> |
| Bicep available to the CLI | `az bicep version` | A version is printed; if not: `az bicep install` |
| Logged in | `az account show --output table` | A row; if not: `az login` |
| Subscription | `az account list --output table` then `az account set --subscription "<name or id>"` | The subscription you may pay for. Start shows it with its name and ID and asks before it creates anything; or pass `-Subscription` |
| Region | `az account list-locations --query "[].name" --output tsv` | Choose a region where Azure SQL Database (and, for `hosting`, Container Apps) are available **(verify)**. Canada East works; a region can refuse Azure SQL provisioning (`RegionDoesNotAllowProvisioning`, for example Canada Central). Azure can leave a Container Apps environment in state `Failed`: treat it as transient, run Stop and Start again (the start script refuses a group that exists). No region is fixed for this project: pass `-Location <region>` or set `$env:MCPTASKS_AZURE_LOCATION = '<region>'` once per shell |
| Provider `Microsoft.Sql` | `az provider show --namespace Microsoft.Sql --query registrationState --output tsv` | `Registered`; if not: `az provider register --namespace Microsoft.Sql --wait` |
| Providers for `hosting` | the same command for `Microsoft.App`, `Microsoft.OperationalInsights`, `Microsoft.KeyVault`, `Microsoft.ManagedIdentity`, and `Microsoft.ContainerRegistry` when the image is built in Azure (no `-Image`) | `Registered`; if not: `az provider register --namespace <name> --wait` (registering needs Contributor; it is a one-time step per subscription, the scripts never do it) |
| Permissions, `database` | `az role assignment list --assignee (az ad signed-in-user show --query id --output tsv) --include-inherited --query "[].roleDefinitionName" --output tsv` | **Contributor** on the subscription is enough. Use your object id as the assignee (the form Start uses); a sign-in name alone can fail, even for an Owner |
| Permissions, `hosting` | the same command | Contributor **and** a role that can create role assignments, for example **Owner** or **User Access Administrator** on the subscription: the deployment gives the managed identity the built-in role "Key Vault Crypto Service Encryption User" on the key (CLD-040) and, when the image is built in Azure, the built-in role AcrPull on the registry (CLD-056). Contributor alone fails with `AuthorizationFailed ... roleAssignments/write`. Start reads your roles and warns; it cannot see custom roles, so it never blocks on this |
| Quota | Portal, Subscriptions, Usage + quotas, filter by your region | Azure SQL logical servers per region and Container Apps environments per region are limited; a new or restricted subscription may need a quota request **(verify the limits)** |
| Image (`hosting` only) | (default: nothing to prepare) | **Default: the image is built in Azure** from this repository with `az acr build` into a Basic registry of the environment: no local Docker, no registry password (section 20.11). Or pass an external image: `-Image <registry>/mcptasks-sample-server:<tag>` (or `$env:MCPTASKS_SAMPLE_IMAGE`), which Azure must be able to pull anonymously; then no registry is created |
| Network | `Invoke-RestMethod https://api.ipify.org` | Start reads your public IPv4 from `api.ipify.org` for the SQL firewall rule and the sample server's ingress restriction. From behind a VPN or a proxy the address Azure sees may differ: use `-AllowedIpRange` for the ingress and see section 20.8 for the SQL rule |

Start runs all of these checks itself before it creates anything and says what is missing, with the fix command.

### 20.3 Create

```powershell
.\eng\azure\Start-AzureEnv.ps1 -Name dev1
```

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `-Name` | string, required | | The environment name: 1 to 16 characters of `a-z`, `0-9`, `-`, starting and ending with a letter or digit. Becomes `rg-mcptasks-dev-<name>`, `sql-mcptasks-dev-<name>` (a **global** DNS name, so a common name can be taken: use another) and the tag `env-name` |
| `-Profile` | `database` or `hosting` | `database` | What to create (section 20.1) |
| `-Databases` | int 1 to 6 | 1 | Number of test databases `db1..dbN` (each billed separately). With `hosting` at most 5, because `app` counts: 6 databases in total is the cap of the cost rules. Never one database per test class |
| `-Location` | string | `$env:MCPTASKS_AZURE_LOCATION` | The Azure region. Neither set: the script stops with "No region is chosen yet" |
| `-Subscription` | string | the current `az` default | Name or ID. Without it the current default is shown and confirmed. With it the script runs `az account set` after you confirm (the default of your shell session changes) |
| `-ExpiresHours` | int 1 to 168 | 8 | Value of the tag `expires` (UTC). A reminder and the sweeper's reference (section 20.9), **not** a timer |
| `-Sku` | `S0`, `S1`, `S2` | `S1` | DTU tier of every database |
| `-Image` | string | `$env:MCPTASKS_SAMPLE_IMAGE` | `hosting` only: an external sample server image (no registry is created, nothing is built). **Without it (and without the variable) the image is built in Azure** into a per-run Basic registry (section 20.11) |
| `-AllowedIpRange` | string | your public IPv4 | `hosting` only: the address or CIDR range allowed to reach the sample (`1.2.3.4` or `1.2.3.0/24`) |
| `-Yes` | switch | off | Do not ask `Create? (y/N)` |
| `-DryRun` | switch | off | Print every `az` command (the checks, the deployments, the firewall rule, the databases, for `hosting` the migrate job) and the plan with the cost; create nothing, call `az` not at all, write no file, ask nothing |

Examples:

```powershell
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Location <region>                                   # database profile, one S1 database
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Databases 3 -Sku S1 -ExpiresHours 4                 # three databases (db1 db2 db3), 4 h reminder
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -Location <region>                   # builds the image in Azure (az acr build)
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -Image <registry>/mcptasks-sample-server:<tag>   # external image, no registry
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -Databases 2 -AllowedIpRange <your range>/24 -Yes
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Subscription "<subscription name or id>"             # another subscription than the default
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -DryRun                              # read what it would do; free
```

**What you see** (database profile; composed from the scripts' messages, **not a captured transcript**; `<...>` are values
you will see in place):

```text
== prerequisites
== plan
Subscription: <subscription name> (<subscription id>)
Environment 'dev1'  profile: database  region: <region>
  resource group : rg-mcptasks-dev-dev1
  SQL server     : sql-mcptasks-dev-dev1
  databases      : db1  (S1 each)
  tags           : purpose=mcptasks-dev, owner=<your signed-in account>, env-name, expires, created, run-id
  expires (UTC)  : <date> <time> (8 h from now; a reminder, see SETUP.md for the sweeper)
  ESTIMATED COST : 0.0403 USD per hour, 0.3226 USD for the 8 h expiry period (list prices of prices.json, an estimate, not a bill)
                   database db1 S1 x 8 h                           0.3226 USD
  secrets file   : <repository>\.secrets\azure-env-dev1.json
Create? (y/N) y
== 1. resource group and SQL server
Deployed rg-mcptasks-dev-dev1. SQL server: sql-mcptasks-dev-dev1
Secrets file written (access restricted to your Windows account (inheritance removed)).
== 2. databases (db1)
Created db1 (S1) for phase 'dev'; MCPTASKS_SQLSERVER_CONNECTION points at 'db1'.

Environment 'dev1' is ready (profile database). Estimated cost 0.0403 USD per hour. The expiry tag (<date> <time> UTC) is only a reminder: drop the environment yourself.
Secrets file (contains the SQL password and connection strings; gitignored; access restricted to your Windows account (inheritance removed)):
  <repository>\.secrets\azure-env-dev1.json
Load a database into the SQL Server tests (external mode) in PowerShell; nothing secret is printed:
  $env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath '<repository>\.secrets\azure-env-dev1.json' | ConvertFrom-Json).databases[0].connectionString   # db1
  .\eng\test-azure-fast.ps1          # SQL Server conformance against that database
See your environments:   .\eng\azure\Show-AzureEnv.ps1
Drop it when done:       .\eng\azure\Stop-AzureEnv.ps1 -Name dev1
```

With `hosting` the steps `3. image: build in Azure into the registry <name> (az acr build)` (or `3. image: external image`),
`4. hosting: environment, Key Vault, migrate job`, `5. migrate`, `6. sample server` follow (with the build route step 1 reads
`... and container registry`) and the end adds `Sample server: https://<app>.<region>.azurecontainerapps.io   (reachable only
from: <your IP or range>)` and, for the build route, `Container registry: crmt<16 hex>   image: crmt<16 hex>.azurecr.io/mcptasks-sample-server:dev-<name>`
(not secrets; also in the secrets file under `registry`).

**What is created, in which order, and how long it takes** (the times in the table are **estimates**; typical measured
times are below the table, from few measurements, not a guarantee):

| Step | Script it calls | Creates | Estimated time |
|---|---|---|---|
| prerequisites, plan, confirmation | `AzureEnvCommon.ps1` | nothing | seconds |
| 0 | the old deployment record check | nothing: a leftover subscription deployment record of an earlier environment of this name (any region) is deleted first, a foreign one stops Start (section 20.8) | seconds |
| 1 | `Invoke-AzureUp.ps1 -Purpose mcptasks-dev` (`main.bicep`) | resource group with the tags, SQL server and its firewall rule; with the build route also the container registry; then the secrets file | 1 to 3 minutes |
| 2 | `New-RunDatabase.ps1 -Phase dev` | firewall rule `runner-dev`, the databases (one deployment) | 1 to 3 minutes |
| 3 (hosting, no `-Image`) | `az acr build` (`Invoke-EnvImageBuild`) | the image `mcptasks-sample-server:dev-<name>` built and pushed inside Azure from a staged copy of the repository | 3 to 8 minutes |
| 4 (hosting) | `Invoke-AzureUp.ps1 -DeployHosting -SkipApp` | Log Analytics, Container Apps environment, Key Vault, key, managed identity, role assignments (Key Vault, and AcrPull on the registry), the `migrate` job | 3 to 6 minutes |
| 5 (hosting) | `Invoke-AzureMigrate.ps1` | runs the schema and the first wrapped key ring key; repeated once after 90 s if the new role has not reached the vault | 1 to 4 minutes |
| 6 (hosting) | `Invoke-AzureUp.ps1 -DeployHosting`, `Wait-AzureApp.ps1` | the sample server (2 replicas); waits for `/health/ready` | 2 to 5 minutes |

A `database` environment is usually ready in about 2 to 6 minutes (estimate). **Typical** (Canada East, profile `hosting`, one S1 database plus the `app` database, wall clock): Start takes about 10 to 12 minutes (about 13 with `-WithBoard`); `az acr build` of the sample image alone takes about 1 min 15 s the first time and less with cached layers. Stop takes 25 to 28 minutes (deleting the Container Apps environment is the slow part; a group with only SQL, registry and Key Vault is dropped in about 5 minutes). Test runs on Azure: Azure fast tier about 6 minutes (local fast subset about 9), Inspector automatic run (2 sessions, 3 tasks each, restart scenario) 14 to 17 minutes, LT-L3 about 18 to 20 minutes per row (two rows), CH-15 (3 instances, 500 tasks) about 5 minutes after its restart.

If a step fails, Start says so, prints that resources exist and are billing, and tells you to run Stop. It deletes nothing
by itself. A name that already exists is refused: nothing is changed, nothing replaced.

**Entra-only authentication (documentation only, not implemented).** The server is created with a SQL administrator and a
generated password, because the test fixtures and `migrate` create contained SQL users with passwords. An Entra-only
server (no password at all) would need `az sql server ad-admin create` and `az sql server ad-only-auth enable`, connection
strings with `Authentication=Active Directory Default`, and a different way to create the application users; the tests and
the sample do not do this yet **(verify before trying)**. Until then the password exists only in your secrets file and in the
deployment record of the environment (section 17).

### 20.4 Using the environment

**The secrets file.** `.secrets/azure-env-<name>.json` at the repository root. The folder is gitignored (`/.secrets/`),
the file was created empty, restricted to your account (Windows: one access rule for you, inheritance removed; Linux and
macOS: mode 600) and only then filled; Start says what it did. It holds the server name, the admin login, **the SQL
administrator password** and one connection string per database (`databases[0]` is `db1`; with `hosting` also
`appDatabase` and `baseUrl`). Never paste it into a chat, an issue, a log or a commit; `eng/Test-NoSecrets.ps1` and the
`.gitignore` rules are the safety net, not the plan. It is removed by Stop.

**Load a connection string without printing it:**

```powershell
# PowerShell (5.1 or 7), from the repository root. Index 0 = db1, 1 = db2, ...
$env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath .\.secrets\azure-env-dev1.json | ConvertFrom-Json).databases[0].connectionString
```

```bash
# bash or zsh with jq, from the repository root (not run (verify))
export MCPTASKS_SQLSERVER_CONNECTION="$(jq -r '.databases[0].connectionString' .secrets/azure-env-dev1.json)"
```

Do not run `echo $env:MCPTASKS_SQLSERVER_CONNECTION` or `Get-Content` without the filter: that prints the password. The
variable lives only in that shell; Start restores your environment variables after it ran.

**Run the SQL Server provider tests (external mode).** Contract: `tests/CLAUDE.md`, section "SQL Server provider tests against
one external database". With the variable set the fixtures start no container and never create or drop a database; they
**reset the one database** they get, and test classes wait for each other. Therefore: **never run two test processes against
the same database at the same time**; give each process its own database (`db1`, `db2`, ...: that is what `-Databases` is for),
and never run the `Conformance` classes and the provider classes in the same process.

```powershell
# fast tier: core unit tests + SQL Server conformance against db1 (the Azure fast tier)
$env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath .\.secrets\azure-env-dev1.json | ConvertFrom-Json).databases[0].connectionString
.\eng\test-azure-fast.ps1

# one group of the provider tests (groups: tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json), on db2
$env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath .\.secrets\azure-env-dev1.json | ConvertFrom-Json).databases[1].connectionString
dotnet build
.\eng\azure\Invoke-AzureFullGroup.ps1 -GroupName g1 -NoBuild
# the same by hand, as tests/CLAUDE.md shows (substitute the classes of the group):
dotnet test --project tests/McpTasks.Durable.SqlServer.Tests --no-build --filter-not-trait "Server=Own" --filter-class "*.SchemaTests" --filter-class "*.CollationTests"
```

Tests marked `[Trait("Server","Own")]` need a server of their own and are excluded; they run only against the local container.
The first connection from a new address can fail until the firewall rule exists (section 20.8).

**Run the system scenarios against a `hosting` environment** (they take a long time; in this project's working rules a
system run needs the maintainer's approval). LT-L3 and CH-15 pass against a `hosting` environment;
the command sequence below is derived from the scripts and the test project and is unverified in this form **(verify)**:

```powershell
.\eng\azure\Wait-AzureApp.ps1 -RunId dev-dev1      # waits for /health/ready and sets MCPTASKS_SYSTEM_TARGET and the MCPTASKS_AZURE_* variables in this shell
$env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath .\.secrets\azure-env-dev1.json | ConvertFrom-Json).appDatabase.connectionString
dotnet test --project tests/McpTasks.SystemTests --filter-trait "Category=System"
```

Against Azure only **LT-L3** (four SQL Server rows) and **CH-15** run; the other cases skip with named gaps. Results are
judged from the database; Azure logs are for diagnosis only, because the log pipeline drops lines under load and a new
workspace is slow. CH-15 is judged from the stored instance of each finished task. LT-L3 is judged on the
mean read rate; both are scaled to the S1 limit of 90 concurrent requests (3 instances for CH-15). That shows the
library works behind the Container Apps ingress with two or more replicas over Azure SQL for those scenarios. It
**does not prove** stop-a-replica, crash, pause, database-outage, failover, restart-revision or CPU-limit behaviour:
CH-03, CH-04, CH-06 and LT-L2 are skipped on Azure (no kill, pause, outage or CPU-limit driver; the table "Azure gaps"
in `tests/McpTasks.SystemTests/CLAUDE.md`), and PostgreSQL rows never run on Azure. Those scenarios stay on the Compose
target (section 21).

**Run the sample (normal or authenticated) on your machine against the Azure database.** Use a database no test run is using
at that moment (for example `db2`), and the admin login, as the hosting deployment does (not run in this form **(verify)**):

```powershell
$cs = (Get-Content -Raw -LiteralPath .\.secrets\azure-env-dev1.json | ConvertFrom-Json).databases[1].connectionString
$env:Tasks__Provider = 'sqlserver'
$env:ConnectionStrings__Tasks = $cs
cd samples\McpTasks.Sample.Server           # or samples\McpTasks.Sample.Authenticated (its README lists the identity settings)
dotnet run -- migrate                        # once: schema and the key ring table
$env:Sample__TrustOwnerHeader = 'true'       # sample server only, local use (no authentication)
dotnet run                                   # listens on http://localhost:5000
```

Details and the settings of the authenticated sample: the READMEs of both samples and `docs/guides/sqlserver.md`. Remove the
`Tasks__*`, `ConnectionStrings__Tasks` and `Sample__*` variables from your shell afterwards.

**Reach the sample of the `hosting` profile.** The URL is printed at the end of Start and is also `baseUrl` in the secrets file
(`.\.secrets\azure-env-dev1.json`; read it with `(Get-Content -Raw ... | ConvertFrom-Json).baseUrl`). The MCP endpoint is
`<baseUrl>/mcp`; the call examples are section 14. The sample has **no authentication**: with `Sample__TrustOwnerHeader=true`
the owner of a request is whatever the header `X-Sample-Owner` says. The only protection is the ingress restriction: only the
address or range of `-AllowedIpRange` (default: your public IPv4 at the time of Start) reaches it, everyone else gets a 403.
Your address changed (another network, a VPN)? Add the new one (not run in this form **(verify)**):

```powershell
$rg = 'rg-mcptasks-dev-dev1'
$app = az containerapp list --resource-group $rg --query "[0].name" --output tsv
az containerapp ingress access-restriction set --name $app --resource-group $rg --rule-name allow-me --ip-address "<your address or range>" --action Allow
```

**Logs and replicas of the `hosting` profile** (for diagnosis only; no test or check result is judged from them):

```powershell
$rg = 'rg-mcptasks-dev-dev1'
$app = az containerapp list --resource-group $rg --query "[0].name" --output tsv
az containerapp replica list --name $app --resource-group $rg --output table            # the 2 replicas
az containerapp logs show --name $app --resource-group $rg --follow --tail 50            # live console logs
az containerapp revision list --name $app --resource-group $rg --output table
az containerapp job execution list --name caj-migrate --resource-group $rg --output table   # the migrate runs
```

**Check that the key ring is protected by Key Vault** (CLD-042; the script reads the key ring rows of the
`app` database and never prints the XML; exit 0 = protected; verified on the ring of a `hosting` environment):

```powershell
.\eng\azure\Test-KeyRingProtected.ps1 -Connection (Get-Content -Raw -LiteralPath .\.secrets\azure-env-dev1.json | ConvertFrom-Json).appDatabase.connectionString
```

### 20.5 Show

```powershell
.\eng\azure\Show-AzureEnv.ps1 [-Subscription <name or id>] [-DryRun]
```

It only reads. For each environment of **yours** (resource group tagged `purpose=mcptasks-dev` whose `owner` tag is your signed-in
account) it prints one line: name, profile, `<databases>x<sku>`, region, expiry (UTC), age and an estimate of the cost so far
(list prices, the `created` tag, at least one started hour), then the local secrets files by name (never content). Example
shape: `dev1  database  1xS1  <region>  expires <date> <time> UTC  age 3.2 h  about 0.16 USD so far`. Warnings:

| Warning | Meaning | Do |
|---|---|---|
| `PAST EXPIRY by N h: drop it with Stop-AzureEnv.ps1 -Name <n> ...` | The reminder time passed. **Nothing was deleted**: Show and Start never delete. The sweeper may delete it 12 h after expiry, but only in its own subscription (section 20.9) | Stop it, or accept the cost |
| `running for N h (more than 24 h)` | Older than a day, whatever the expiry says | Stop it unless you need it |
| `No environment in Azure for: <name>` | A secrets file exists without a group (Stop ran halfway, or another subscription is the default) | `Stop-AzureEnv.ps1 -Name <name>` cleans up and removes the file |
| `no readable expires tag` | The group was edited by hand | Check the tags in the portal |

The cost so far assumes the environment ran the whole age with its profile and databases; it ignores a database you deleted by hand.

### 20.6 Drop

```powershell
.\eng\azure\Stop-AzureEnv.ps1 -Name dev1                  # one environment
.\eng\azure\Stop-AzureEnv.ps1 -All                        # every environment of yours
```

| Parameter | Default | Meaning |
|---|---|---|
| `-Name` | required unless `-All` | The environment |
| `-All` | | Every group tagged `purpose=mcptasks-dev` **and** with your owner tag. Never a group of someone else, never a CI group |
| `-Subscription` | current default | As in Start |
| `-Retries`, `-RetrySeconds` | 3, 20 | Passed to `Invoke-AzureDown.ps1` (retry of delete, purge and verification) |
| `-Yes` | off | Do not ask `Delete? (y/N)` |
| `-DryRun` | off | Print the commands: `az keyvault list-deleted`, `az group delete`, `az keyvault purge`, `az deployment sub delete --name mcptasks-dev-<name>`, `az group list --tag run-id=dev-<name>`; delete nothing |

Stop first checks the group: it must carry `purpose=mcptasks-dev`, `env-name=<name>` and **your** owner tag. A CI group
(`purpose=mcptasks-ci`), an untagged group, a group of another owner or a group with disagreeing tags is **refused** (message,
exit 1). Then it shows what will be deleted and asks:

```text
Subscription: <subscription name> (<subscription id>)
== will be deleted
  environment dev1: resource group rg-mcptasks-dev-dev1
    then the soft-deleted Key Vault kv-mt-<16 hex> is purged (if the hosting profile created it),
    the subscription deployment record mcptasks-dev-dev1 is deleted (it would pin the region of the next Start; a missing record is fine; the container registry is part of the group), and
    the local secrets file <repository>\.secrets\azure-env-dev1.json is removed once nothing is left.
Delete? (y/N)
```

It then runs `Invoke-AzureDown.ps1`: deletes the group (and with it the container registry and its image), purges the
environment's soft-deleted vault, **deletes the subscription-level deployment record `mcptasks-dev-<name>`** (section 20.8),
verifies with `Test-AzureClean.ps1` (group, tagged groups and resources, the list of soft-deleted vaults **and the
deployment record**), retrying up to 3 times.
Output ends with `Clean: nothing of run dev-dev1 is left.`, `Removed <repository>\.secrets\azure-env-dev1.json` and
`Done: nothing is left.` (exit 0). Run it twice, or after a Start that failed halfway: a group that does not exist is not an
error, the vault and the file are still cleaned.

**When it says `NOT CLEAN`** (exit 1; the secrets file is kept): it lists what is left and the commands. By hand:

```powershell
az group delete --name rg-mcptasks-dev-dev1 --yes                                              # a group that did not delete
az keyvault list-deleted --resource-type vault --query "[?name=='kv-mt-<16 hex from the message>']"   # shows its location
az keyvault purge --name kv-mt-<16 hex from the message> --location <location from the line above>
az deployment sub delete --name mcptasks-dev-dev1                                              # a leftover deployment record (see 20.8)
.\eng\azure\Stop-AzureEnv.ps1 -Name dev1                                                       # verify again
```

A soft-deleted vault is not billed but keeps its name; if the purge is refused, the vault has purge protection on (it is off
here on purpose) or you lack `Microsoft.KeyVault/locations/deletedVaults/purge/action`.

### 20.7 Safety and cost rules

- The `expires` tag is a **reminder**. Nothing deletes your environment at that time; only the sweeper may, later (20.9).
- **Never leave a `hosting` environment running overnight**: about 4.53 USD per day (about 4.69 USD with the registry of the build route, which bills 0.167 USD per day while it exists). A `database` environment costs about 0.97 USD per day per S1 database.
- Stop it when you finish; run `Show-AzureEnv.ps1` at the start of every day.
- Have a **budget alert that sees your environments**: `foundation/budget.bicep` counts the tag `purpose=mcptasks-dev`
  (and `mcptasks-ci` by default), but only in the subscription where you deployed it. Deploy it there, or add a budget by
  hand (Portal, Cost Management, Budgets, filter by Tag `purpose = mcptasks-dev`) **(a manual step, section 9)**.
- One environment per name; `-Databases` at most 6 in total; no database per test class.
- Never commit or share the secrets file; `.secrets/` is gitignored.
- Stop refuses groups that are not yours or not dev environments; it is still your subscription: check the plan it prints.

### 20.8 Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `Not logged in to Azure: run az login` | No session, or it expired | `az login`; `az account show` |
| `Subscription '<x>' was not found ...` | Wrong name or ID, or another tenant | `az account list --output table`; log in to the right tenant |
| `No region is chosen yet` | Neither `-Location` nor `MCPTASKS_AZURE_LOCATION` | `-Location <region>` or `$env:MCPTASKS_AZURE_LOCATION = '<region>'` |
| `Resource provider Microsoft.X is not registered` or `MissingSubscriptionRegistration` | First use in this subscription | `az provider register --namespace Microsoft.X --wait`, then Start again |
| `Bicep is not available` | The CLI has no Bicep | `az bicep install` |
| `RegionDoesNotAllowProvisioning`, `ProvisioningDisabled`, `LocationNotAvailableForResourceType`, or a SKU or quota error | The region has no capacity for Azure SQL, the SKU or Container Apps, or a quota is reached | Another `-Location`; `az sql db list-editions --location <region> --edition Standard --output table` **(verify)**; a quota request in the portal. Run Stop first to clean up the part that was created |
| `AuthorizationFailed ... roleAssignments/write` (profile `hosting`) | Contributor cannot create the Key Vault role assignment | Ask for Owner or User Access Administrator on the subscription, or use `-Profile database`. Stop, then Start again |
| `ServerNameAlreadyExists` / the SQL server name is taken | `sql-mcptasks-dev-<name>` is a global name | Stop (cleans up), then another `-Name` |
| `VaultAlreadyExists`, `Vault ... exists in soft-deleted state` | A soft-deleted vault of the same name (an earlier environment of the same name) | `.\eng\azure\Stop-AzureEnv.ps1 -Name <name>` purges it; or `az keyvault purge --name <kv-mt-...> --location <region>` |
| `Cannot open server ... client with IP address '...' is not allowed` | Your address is not the one Start saw (VPN, new network) | `az sql server firewall-rule create --resource-group rg-mcptasks-dev-<name> --server sql-mcptasks-dev-<name> --name me --start-ip-address <ip> --end-ip-address <ip>` (the address is in the error text) |
| `Environment '<name>' already exists` | The name is in use | Another name, or Stop it first |
| `InvalidDeploymentLocation ... Invalid deployment location '<new region>'. The deployment '<name>' already exists in location '<old region>'` | A subscription-level deployment record `mcptasks-dev-<name>` is left from an earlier environment of that name (for example a group deleted by hand). It lives outside the resource group and pins its location | Start deletes a leftover record of that name by itself (when no group exists) and stops with a clear message for a record that is not a developer environment of that name. By hand: `az deployment sub show --name mcptasks-dev-<name> --query location` to see it, then `az deployment sub delete --name mcptasks-dev-<name>`; or Start again in the old region. Stop deletes it and `Test-AzureClean.ps1` reports it as `subscription deployment record` (not clean) until it is gone |
| `WARNING: Could not read your role assignments: make sure you have Contributor ...` although you are Owner | `az role assignment list --assignee <sign-in name>` fails for some accounts (guests, federated or renamed accounts, Microsoft accounts), and Microsoft Graph, which gives your object id, can be blocked | Start asks Microsoft Graph quietly for your object id (`az ad signed-in-user show`), then tries your user principal name and sign-in name; a service principal sign-in uses its application id. The warning is advice only and never blocks; if Graph is blocked it can still appear: check by hand with `az role assignment list --assignee <your object id> --include-inherited --query "[].roleDefinitionName" --output tsv` |
| `az acr build` fails with `TasksOperationsNotAllowed`, `ACR tasks are not supported` or "build" is not allowed (profile `hosting`, build route) | The subscription or the registry SKU or an Azure Policy blocks ACR Tasks (some free, trial and sponsored subscriptions do) | Section 20.11. Fix: ask your administrator to allow ACR Tasks, or build somewhere else and use the external route: `docker build -f samples/McpTasks.Sample.Server/Dockerfile -t <image> .` then push and `-Image <image>` |
| `az acr build` shows `UnicodeEncodeError` or stops streaming the log | The Windows console code page cannot print a character of the log; the script sets `PYTHONIOENCODING=utf-8` for the call | Look at the build in the portal (the registry, Services, Tasks, Runs) or `az acr task list-runs --registry <name> --output table`; start again after Stop |
| The migrate job or the app fails with `unauthorized`, `failed to pull image` or `ImagePullBackOff` (build route) | The AcrPull role of the identity has not reached the registry yet (can take a few minutes **(verify)**), or the image tag is not in the registry | `az acr repository show-tags --name <registry> --repository mcptasks-sample-server`; wait and Stop, then Start again; the registry and image names are in the secrets file under `registry` |
| `KeyCreationParametersDidNotMatchExistingKey (BadRequest): The key 'dataprotection' already exists, but the specified key creation parameters did not match ...` in the module `key-vault` | A deployment sent values for the vault key that differ from the existing key. A Key Vault key cannot be updated: only its first version can be created. The templates give the key no tags and constant properties, and Start passes one `expires` value to all its deployments (CLD-059) | A half-created environment cannot be repaired in place: drop it and start again: `.\eng\azure\Stop-AzureEnv.ps1 -Name <name>` (deletes the group, purges the soft-deleted vault and deletes the deployment record), then `Start-AzureEnv.ps1` again. Do not try to edit the key |
| `The migrate job failed` | A new role assignment has not reached the vault (the script already repeats once) or the sample image cannot be pulled | `az containerapp job execution list --name caj-migrate --resource-group <rg>`; wait a few minutes and run Stop, Start again; an external image must be pullable anonymously |
| The sample answers 403 | Your address is not in the ingress restriction | The `access-restriction set` command of 20.4 |
| `Resource group rg-mcptasks-dev-<name> was not found` (Stop) | Already deleted, never created, or another subscription is the default | The script still cleans up the vault and the file. Other subscription: `-Subscription` |
| `Refusing to delete ...: another owner` | You are signed in with another account than the one that created it | Sign in with the creating account; the script never deletes another person's environment (use the portal if you are certain) |
| The secrets file is missing | Deleted by hand, or Start ran in another checkout | The password is not recoverable from the console. Run Stop and Start again (a new environment, a new password) |
| `az` works but Show lists nothing | Another default subscription, or another account | `az account show`; `-Subscription` |
| The Container Apps environment is in state `Failed` right after creation | Transient failure on the Azure side | Stop, then Start again (the start script refuses a group that exists) |
| After `az containerapp revision restart` the old replicas stop late (45 s or more) | A restart starts the new replicas first and signals the old ones late, so the drain window starts late | Long tasks in tests must outlast grace + 240 s; a restart is the planned-stop case |
| A scale change replaces every replica | A scale change creates a new revision that replaces all replicas; scale-in by exactly one replica cannot be provoked from the CLI | Use the restart scenario for the planned stop |
| Requests fail above about 90 concurrent | The S1 database allows 90 concurrent requests | The Azure scenarios are scaled to it (CH-15: 3 instances); do not raise the tier for a test |

### 20.9 What the sweeper does and does not do

`Remove-ExpiredRuns.ps1` deletes groups tagged `purpose=mcptasks-ci` whose `expires` tag has passed, and groups tagged
`purpose=mcptasks-dev` whose `expires` tag is more than **12 hours** in the past (the grace period, `-DevGraceHours`,
default 12, so that an environment in use is not deleted at the minute it expires; a CI group has none). It purges soft-deleted vaults of
both kinds. The repository's workflow `.github/workflows/azure-sweeper.yml` is written to run it hourly with the
**CI identity**; the CI identity works in the `azure` workflow runs, the sweeper workflow itself is unverified on GitHub **(verify)**. Conditions:

- It acts **only in the subscription its identity is in**. The sweeper is a safety net for your environments only when
  the CI identity runs it in the **same subscription**: then an environment with `-ExpiresHours 8` is deleted at the
  earliest 20 hours after it was created, plus up to one hour for the schedule. In **another subscription, or with no CI
  identity at all, the sweeper does nothing for you** and the expiry tag is only a reminder shown by `Show-AzureEnv.ps1`.
- You can run it yourself with your own `az login`: `.\eng\azure\Remove-ExpiredRuns.ps1 -DryRun` lists what it would
  delete. It looks at every group with those tags in the subscription, including those of other people.
- Groups without a readable `expires` tag are reported and left alone.
- It does not replace Stop: a vault is purged only after its group is gone (the next run), and a deleted environment's
  secrets file stays on your disk until you run Stop (or delete it).

### 20.10 A worked example, from nothing to dropped

```powershell
az login                                                         # 1. sign in
az account set --subscription "<name or id>"                     # 2. choose the subscription
$env:MCPTASKS_AZURE_LOCATION = '<region>'                        # 3. choose the region (once per shell)
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -DryRun                # 4. read the plan and every az command; free
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Databases 2           # 5. create (answer y); about 2 to 6 minutes
$env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath .\.secrets\azure-env-dev1.json | ConvertFrom-Json).databases[0].connectionString   # 6. load db1, nothing is printed
.\eng\test-azure-fast.ps1                                        # 7. core unit tests + SQL Server conformance on Azure SQL
.\eng\azure\Show-AzureEnv.ps1                                    # 8. age, expiry and estimated cost so far
.\eng\azure\Stop-AzureEnv.ps1 -Name dev1                         # 9. drop (answer y); group deleted, vault purged, verified, file removed
.\eng\azure\Show-AzureEnv.ps1                                    # 10. "No environment of yours in Azure."
```

### 20.11 The sample server image: built in Azure, or an external image (profile `hosting`)

Requirements: `docs/specs/cloud.md` CLD-056 (and CLD-057, CLD-058 for the deployment record and role check rows of 20.8).
**Verified against Azure**: the image is built with `az acr build`, pulled by the managed identity (AcrPull), and the key
ring is wrapped by Key Vault. The checklist below shows which items are verified.

| Route | How | Needs | Creates a registry |
|---|---|---|---|
| **Default: build in Azure** | `Start-AzureEnv.ps1 -Name dev1 -Profile hosting -Location <region>` (no `-Image`, `MCPTASKS_SAMPLE_IMAGE` unset) | Your own `az login`; the right to run ACR Tasks; Owner or User Access Administrator (the AcrPull role assignment); no local Docker, no registry password | Yes: `crmt<16 hex>` in the environment's group, Basic SKU, admin user disabled |
| External image | `-Image <registry>/mcptasks-sample-server:<tag>` (or the variable) | The image exists and anonymous pull works (the templates configure no credential for an external registry) | No |

**What the default route does, in this order** (`Start-AzureEnv.ps1`; the dry run prints every command):

1. The check of a leftover deployment record (20.8), then `az deployment sub create` of `main.bicep` with `deployRegistry`: the
   resource group, the SQL server and **the registry** (`modules/container-registry.bicep`: Basic, admin user disabled; anonymous
   pull does not exist on Basic and is off). The registry name `crmt<16 hex>` is derived from the run ID (5 to 50 lowercase
   letters and digits, globally unique through the hash) and, with the login server, written to the secrets file under `registry`.
2. The databases.
3. **`az acr build`**: the script copies only what the Dockerfile needs (`global.json`, the root `Directory.*.props`,
   `.editorconfig`, `README.md`, `src/` and `samples/`, without `bin`, `obj`, `.git`, `artifacts`, `TestResults`, `.env*`,
   `*.local.json`, `*.private.*`) into a temporary folder, uploads that folder, and the registry builds
   `samples/McpTasks.Sample.Server/Dockerfile` and stores `<registry>.azurecr.io/mcptasks-sample-server:dev-<name>` (the tag is the run ID).
   The repository root is never uploaded (it holds `.secrets/` with your SQL password); the temporary folder is removed afterwards.
   Nothing runs on your machine but `az`; no registry credential is created or stored.
4. `az deployment sub create` with `-DeployHosting -SkipApp`: the environment, the Key Vault and the identity, the role
   assignment **AcrPull** (built-in role, scope: the registry only) for the identity, and the `migrate` job, whose `registries`
   entry names the identity (no password).
5. `migrate` (its image is pulled with the identity), 6. the deployment with the app (the same registry entry), then the wait for `/health/ready`.

**Cost.** Basic registry list price 0.167 USD per day (about 5 USD a month, billed while it exists, region dependent
**(verify for your region)**); the plan counts every started day of the expiry period (one day at the default 8 hours), the hourly
figure 1/24 of a day: 0.1956 USD per hour and 1.7084 USD for 8 hours against 0.1886 and 1.5414 with `-Image` (section 20.1). The
build itself is billed per second of ACR Tasks time (list price about 0.0001 USD per second **(verify)**, a few cents for one build) and is not counted. Teardown: deleting the resource group deletes
the registry and its image (`Stop-AzureEnv.ps1` needs no extra step and `Test-AzureClean.ps1` finds nothing of it).

**Permissions.** Creating the registry needs Contributor. Creating the AcrPull assignment needs a role that can write role
assignments (Owner, User Access Administrator or Role Based Access Control Administrator): the same you already need for
the Key Vault role, so nothing new for the `hosting` profile. Running the build needs the right to queue an ACR task on the
registry: Contributor on the subscription includes it (the registry is created by you in your own group).

**Checklist of the build route (ticked = verified against Azure; an open item is unverified):**

- [x] **ACR Tasks are allowed in your subscription and region.** Check before: `az provider show --namespace Microsoft.ContainerRegistry --query registrationState --output tsv`
      says `Registered`. A subscription can still block tasks (free, trial or sponsored offers, an Azure Policy, a region without
      ACR Tasks): the first `az acr build` then fails with `TasksOperationsNotAllowed` or a similar message (20.8). What to do: ask the
      administrator to allow ACR Tasks (or to exempt this resource group), try another `-Location`, or use the external route.
- [x] The registry name is free (it is derived from the run ID, the same name on every start of one environment); a clash is very unlikely; `az acr check-name --name <registry>` before a retry tells.
- [x] The role assignment **AcrPull** is created (`az role assignment list --scope <registry resource id> --query "[].roleDefinitionName"`) and has reached the registry
      before the migrate job pulls: a first pull right after the assignment can fail for a few minutes (the migrate step repeats once after 90 s;
      the app is deployed after migrate).
- [x] The build streams its log on your console (Windows PowerShell); if the log stops with an encoding error the build still runs in Azure (20.8).
- [x] The build finishes (typically 1 min 15 s for a first build; the table estimate is 3 to 8 minutes) and `az acr repository show-tags --name <registry> --repository mcptasks-sample-server` lists `dev-<name>`.
- [x] The app and the job show `registries` with the identity and no `passwordSecretRef`: `az containerapp show --name ca-sample --resource-group <rg> --query properties.configuration.registries`.
- [x] No registry credential exists: `az acr show --name <registry> --query adminUserEnabled` says `false`.
- [x] After Stop ("Done: nothing is left"): `az acr show --name <registry>` and `az deployment sub show --name mcptasks-dev-<name>` both say not found.

A root `.dockerignore` is not needed for this route (the script stages the context itself); `docker build` on your own
machine still uploads the whole repository root as its context unless a `.dockerignore` exists.

## 21. Tests that are not automatic, and how to run them locally

**You need before this section:** nothing in Azure. Everything here runs on your machine (Docker for most). Run the
commands from the repository root; a full run of several projects needs the maintainer's approval in this project's
working rules. The short subset is `eng/test-fast.ps1`.

| What | Why it is separate | Cost | Run it locally |
|---|---|---|---|
| **The Keycloak part and the slow test of the authenticated sample tests**, `tests/McpTasks.AuthenticatedSample.Tests`: 20 Keycloak tests (three login and key-rotation classes) and the 8 minute test marked `Slow=true`, out of 115 tests. The other 95 (rejection cases, owner isolation, real signed tokens from a local issuer) are in the short subset | Too slow for the short subset | 2 to 4 minutes for the Keycloak part (the 95 local-issuer tests take about 90 s of the short subset's about 395 s) plus the build, and about 8 more minutes for the slow test; needs Docker (PostgreSQL and Keycloak containers) | Everything (full run): `dotnet test --project tests/McpTasks.AuthenticatedSample.Tests`; the short subset part alone is in `eng/test-fast.ps1` (`--filter-not-trait "Realm=Keycloak" --filter-not-trait "Slow=true"`) |
| **The SQL Server tests that need their own server** (`[Trait("Server","Own")]`): six test files (`ConnectionTests`, `DiagnosticsTests`, `GuardrailTests`, `MigrationTests`, `OldestVersionAndRegistrationTests` and `RoleTests`, whole classes or single methods). They need `sa`, `CREATE DATABASE`, a second server or a TCP forwarder, which Azure SQL Database does not give | `azure-groups.json` excludes them (`ownServer` for the two whole classes, `--filter-not-trait "Server=Own"` for the methods): they never run in Azure | Container mode, a few minutes; Docker | `dotnet test --project tests/McpTasks.Durable.SqlServer.Tests --filter-trait "Server=Own"` (with `MCPTASKS_SQLSERVER_CONNECTION` unset) |
| **The external-mode run of the other SQL Server provider classes** | Needs a database in Azure | Per group about 2 minutes | Section 20.4; `tests/CLAUDE.md`, "SQL Server provider tests against one external database" |
| **The system scenarios** on the Compose target: all of them on PostgreSQL and SQL Server, among them CH-03, CH-04, CH-06 and LT-L2 (stop a replica, crash, pause, database outage, failover, CPU limit), which Azure **does not prove** (CLD-028; only LT-L3 and CH-15 run there, section 20.4) | Long; Azure has no kill, pause, outage or CPU-limit driver | Well over an hour for all of them on both providers; Docker; the SQL Server image is about 1.7 GB | `dotnet test --project tests/McpTasks.SystemTests --filter-trait "Scenario=CH-03"` (see `tests/McpTasks.SystemTests/CLAUDE.md` and its README) |
| **The Keycloak Compose profile `auth`** (a real identity provider for the authenticated sample) | Local only; not part of Azure; **the authenticated sample is not deployed by the Azure environment** (the Azure sample is `McpTasks.Sample.Server`, no authentication, locked to your IP) | About 1 minute to start after the first image pull | `docker compose -p mcptasks-auth --profile auth up --wait` in `deploy/compose` and `down --volumes --remove-orphans` afterwards (`deploy/compose/README.md`) |
| **The MCP Inspector end-to-end tests** | Optional by design; need Windows, Node, Chrome and visible windows. The tools also run against an Azure environment (`-Target azure`): no scale-in scenario there; the restart scenario is timed at grace + 240 s | Minutes, interactive | `eng/inspector-e2e/README.md` (never run unasked) |
| **The runtime board** (`samples/McpTasks.RuntimeBoard`) | A local dev tool (PostgreSQL or SQL Server), not in the solution; against an Azure environment it runs on your machine (section 22) | Seconds | `docker compose --profile postgres --profile board-postgres up --build --wait` in `deploy/compose` (`samples/McpTasks.RuntimeBoard/README.md`) |
| **PostgreSQL in Azure** | Not used: there is no PostgreSQL step in the Azure tiers; PostgreSQL with the signal broker is tested locally only, never on Azure | n/a | The local provider tests; `eng/test-fast.ps1` runs them |
| **The sample server's Key Vault settings outside Azure** (`Sample__DataProtection__KeyVaultKeyId`, `Sample__DataProtection__ManagedIdentityClientId`) | Only the Azure deployments set them: the key ring there is always wrapped (section 19). Compose and a local sample leave them unset, and the key ring in the task database is then stored unencrypted (the server logs a warning outside Development) | n/a | `samples/McpTasks.Sample.Server/README.md`; with your own `az login` the sample can wrap with a vault you own |

## 22. Runtime board against the environment

Requirements: `docs/specs/cloud.md` CLD-060 to CLD-064. The scripts are verified against Azure SQL Database (section 22.4).

The runtime board (`samples/McpTasks.RuntimeBoard`, `samples/McpTasks.RuntimeBoard/README.md`) is a live web page with the replicas of the sample server, the tasks running on each, the queue, the outcomes and the events. For an Azure environment it runs **on your machine**, reads the task database `app` over an encrypted connection and creates **no Azure resource**: the cost estimate of section 20.1 does not change. It needs the `hosting` profile (the database `app` exists only there), the .NET SDK (the board is built from the repository) and Windows PowerShell 5.1 (the user is created with `System.Data.SqlClient`; no `sqlcmd` is needed). In PowerShell 7 it works only where `System.Data.SqlClient` exists, and says so otherwise.

### 22.1 Open it

```powershell
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -Location <region> -WithBoard   # new environment, board at the end
.\eng\azure\Show-AzureBoard.ps1 -Name dev1                                              # board for an environment that already exists
.\eng\azure\Show-AzureBoard.ps1 -Name dev1 -Stop                                         # stop the board only
```

Both print `http://127.0.0.1:18090` (`-BoardPort <1024-65535>` changes the port) once `/api/snapshot` answers with provider `sqlserver` and no error. What happens, in order:

1. A password is generated for the SQL user `mcptasks_board` (32 letters and digits). It is never printed, never on a command line, and only stored in the secrets file `.secrets/azure-env-<name>.json` under the key `board` (together with the connection string `Server=<server>.database.windows.net;Database=app;User Id=mcptasks_board;Password=<generated>`).
2. `samples/McpTasks.RuntimeBoard/sql/board-readonly-login.sql` runs against the database `app` as the SQL administrator of the environment (a contained database user on Azure SQL). It is safe to repeat; it resets the password.
3. The login is proven: it can read the columns the board shows and cannot read the column `request` (SQL error 230). If that is not so, nothing is started.
4. The board is published into `.secrets/board-<name>/bin`, started hidden with `MCPTASKS_BOARD_PROVIDER=sqlserver`, `MCPTASKS_BOARD_CONNECTION`, `MCPTASKS_BOARD_PORT` and `MCPTASKS_BOARD_BIND=127.0.0.1` set in that process only, and its PID and port are written to `.secrets/board-<name>/board.json`. Its two log files are in the same folder.

Without `-Stop`, a second `Show-AzureBoard.ps1` for a running board refuses and prints its URL. `Show-AzureEnv.ps1` says which environments have a running board. `Stop-AzureEnv.ps1` stops the board **first** (by its PID file; it only stops a `dotnet` process) and removes `.secrets/board-<name>/`; the credentials go with the secrets file. The firewall rule for your public address, created when the environment was created, is the only network access the board needs. If you work from another network later, see 22.3.

### 22.2 What it shows, and what it cannot read

Replicas as lanes (leader marked, dead and drained ones greyed for ten minutes), the tasks on each, the queue length and age, the last finished tasks with their outcomes, per-minute counts and the events. The login `mcptasks_board` can `SELECT` only the columns the board shows: **not** `request`, `answer`, `result` or `tool_version`, and it cannot insert, update, delete or execute (`samples/McpTasks.RuntimeBoard/README.md`, "The read-only login").

**It stays on this machine.** The board binds to `127.0.0.1` and has **no login of its own**; do not change `MCPTASKS_BOARD_BIND`, do not forward its port and do not run it on a shared machine. The only secret is the board password in the secrets file, which can read the instance and task metadata (tool names, owner ids, status messages) of that one environment.

### 22.3 Troubleshooting

| Message or symptom | Cause | Do |
|---|---|---|
| `SQL error 40615` (or `40914`) while connecting | The SQL firewall does not allow your current public address (it was added when you created the environment) | Add it: `az sql server firewall-rule create --resource-group rg-mcptasks-dev-<name> --server sql-mcptasks-dev-<name> --name board-me --start-ip-address <your IPv4> --end-ip-address <your IPv4>`; it is deleted with the group |
| `SQL error 18456` Login failed for `sa`-like admin | The secrets file belongs to another environment or the password was changed | Check the file name; if it is stale, `Stop-AzureEnv.ps1 -Name <name>` |
| `SQL error 15151` or 229 while creating the user | The administrator cannot create users on that database, or the script was connected to `master` | The script must run in the task database `app` as the SQL administrator of the environment (the scripts do) |
| `SQL error 18456` for `mcptasks_board` in the board log | The stored password does not match | `.\eng\azure\Show-AzureBoard.ps1 -Name <name>` checks the login and recreates it with the stored password |
| `Port 18090 ... is in use` | Another board or program | Use `-BoardPort 18091`, or `Show-AzureBoard.ps1 -Name <other> -Stop` |
| `dotnet publish of the board failed` | The SDK is missing or the repository does not build | `dotnet --version`; run `dotnet build` in the repository |
| `The board did not become healthy` | The board cannot reach the database (the message shows its error and the log tail) | Read `.secrets/board-<name>/board.err.log`; check the firewall row above |
| The board page shows an error banner | The database is unreachable or a column is missing | The page keeps polling; check the environment with `Show-AzureEnv.ps1` |

### 22.4 What is verified on Azure SQL

- The Azure SQL branch of `board-readonly-login.sql` (`SERVERPROPERTY('EngineEdition') = 5`, `CREATE USER ... WITH PASSWORD`) creates the contained user, and the grants and the `DENY` apply.
- The contained user connects with `Server=<server>.database.windows.net;Database=app;User Id=mcptasks_board`, and the board shows the replicas by name.
- Reading `request` or `result` fails with error 230; writes fail with error 229.
- After `Stop-AzureEnv.ps1` there is no `dotnet` process of the board and `.secrets/board-<name>/` is gone.

## 23. Broker tier (Azure only)

Requirements: `docs/specs/cloud.md` CLD-067 to CLD-072. The broker steps and the sample server with the broker run on
Azure as part of the parity run (section 24). The templates build and lint offline, and the scripts pass their dry runs
and self-tests (`Test-AzureScripts.ps1`). No GitHub workflow runs this tier: you start it by hand with your own
`az login`. Facts marked **(verify)** are unverified.

The Service Bus signal broker (`src/McpTasks.Durable.AzureServiceBus`) has no local run: no emulator, no container. Its
test project (`McpTasks.Durable.AzureServiceBus.Tests` under `tests/`, written by the `tests` module) runs only against
this resource. Every other path (the CI tiers, `Start-AzureEnv.ps1` without `-WithServiceBus`) creates no namespace:
it is an opt-in parameter of `deploy/azure/main.bicep`, off by default.

The stores are PostgreSQL and SQL Server (and Azure SQL); the signal broker is optional with both (DD-14). With a broker
the instances run in broker mode (work wake-ups and targeted signals instead of polling, the leader on a schedule);
without one they run in polling mode with the idle back-off (DD-15). In Azure this tier covers Azure SQL with the
broker; Azure SQL in polling mode is the Azure fast and full tiers; PostgreSQL (also with the broker) is tested locally
only.

### 23.1 What the template creates

| | Service Bus (`deploy/azure/modules/service-bus.bicep`, `deployServiceBus`) |
|---|---|
| Resource | Namespace `sb-mt-<16 hex>` (named from a hash of the run ID), **Standard**, **local (SAS) auth off** |
| Content | Queues `work` (no sessions, message TTL 10 min) and `signals` (sessions on, including the fixed session `leader`; message TTL 15 min), both lock 30 s, max delivery count 10, no dead-lettering on expiry, no duplicate detection (SBR-008). Besides them, the tests' namespace has the numbered pairs `work-1`/`signals-1` ... `work-16`/`signals-16` with exactly the same settings, one pair per test deployment in broker mode (CLD-073, section 24); the sample server's own namespace has only `work` and `signals` |
| Data access | Azure roles **Azure Service Bus Data Sender** and **Azure Service Bus Data Receiver** at the namespace, for you. With `hosting` the sample server gets a **second namespace of its own** (`appServiceBusName`, the same queues, the roles for the managed identity only): the Service Bus tests need exclusive use of the `leader` session, so they never share a namespace with a running server |
| Rights to create it | Contributor **and** Owner, User Access Administrator or Role Based Access Control Administrator (Azure role assignments) |
| List price (US East, `deploy/azure/prices.json`, **verify for your region**) | 0.0135 USD per hour of each namespace, per started hour (two with `hosting`); 13 million operations a month are included (a run stays far below) |
| Not included | No Premium features, no private endpoint |

The namespaces are in the run's resource group, carry the four tags and are deleted with it: `Stop-AzureEnv.ps1` and
`Invoke-AzureDown.ps1` need no extra step, and Service Bus does not soft-delete.

### 23.2 Run the tier (one command: create, test, always drop)

```powershell
az login
$env:MCPTASKS_AZURE_LOCATION = '<region>'
.\eng\azure\Invoke-AzureTier.ps1 -Tier broker -DryRun         # prints every step and az command, creates nothing
.\eng\azure\Invoke-AzureTier.ps1 -Tier broker                 # fast subset on Azure SQL with Service Bus + broker tests
.\eng\azure\Invoke-AzureTier.ps1 -Tier broker -WithSample     # also: the sample server with the broker on becomes ready
.\eng\azure\Invoke-AzureTier.ps1 -Tier broker -SystemTests -BudgetUsd 1.60   # also the Azure system scenarios
```

PostgreSQL never runs in Azure: this tier has no PostgreSQL step. The `sqlserver` tier of
`eng/test-azure-fast.ps1` (the Azure fast tier, section 20.4) is unchanged.

**Never run two of these test steps at the same time, and never against the namespace of a running server.** The
Service Bus tests need exclusive use of the namespace's `leader` session.
`eng/test-azure-fast.ps1` runs its steps one after the other; do not start two copies of the tier against
the same environment, and never set `MCPTASKS_SERVICEBUS_NAMESPACE` to `serviceBus.appNamespace` (the sample server's
own namespace in the secrets file of a `hosting` environment).

What `Invoke-AzureTier.ps1` does, in order:

1. Prints the list-price estimate of one run and **refuses to create anything above `-BudgetUsd`** (default 1.00).
2. Calls `Start-AzureEnv.ps1` with a fresh environment name `t-broker-<6 random characters>` (or `-Name`), expiry 3 h:
   profile `database`, one S2 database (like the Azure fast tier), `-WithServiceBus`. With `-WithSample` (or
   `-SystemTests`) profile `hosting` instead: the sample server runs on SQL Server **with the broker on**, on its own
   namespace, and Start waits until its `/health/ready` answers 200 (`-Image` or the build in Azure, section 20.11).
   Start shows the plan and asks `Create? (y/N)` unless `-Yes`.
3. Waits `-RoleWaitSeconds` (default 120): a new data role can take minutes to apply **(verify the time)**.
4. Reads the secrets file and sets, in its own process only (your values are restored afterwards; nothing secret is
   printed), the variables of 23.3, then runs `eng/test-azure-fast.ps1 -Tier broker`: the fast subset against Azure
   SQL (core unit tests, SQL Server conformance) with the namespace set, the SQL Server provider tests tagged
   `Broker=Real` (two instances through the real Service Bus, `Server=Own` excluded) and
   `McpTasks.Durable.AzureServiceBus.Tests` with `--filter-trait "Category=Azure"` and the authenticated sample tests
   with `Broker=Real` (23.6), one after the other.
   With `-SystemTests` also `dotnet test --project tests/McpTasks.SystemTests --filter-trait "Category=System"`
   against the sample server (what that proves and does not prove: section 20.4, CLD-028).
5. **Always** runs `Stop-AzureEnv.ps1 -Name <environment> -Yes` (also after a failed or cancelled step): delete the
   group, purge the vault, delete the deployment record, verify that nothing is left. Exit 0 only when the tests passed
   **and** nothing is left; otherwise it prints the Stop command to finish by hand.

Other parameters: `-Location`, `-Subscription`, `-DataPrincipalId <your object id>` (when Microsoft Graph cannot be
read; `az ad signed-in-user show --query id --output tsv`), `-Image` (with `-WithSample`), `-Yes`, `-DryRun`.

| Tier | Creates | Runs | Estimate of one run (list prices) | Time |
|---|---|---|---|---|
| `broker` | SQL server, one S2 database, Service Bus namespace | fast subset on Azure SQL, SQL Server `Broker=Real` tests, `McpTasks.Durable.AzureServiceBus.Tests`, authenticated sample `Broker=Real` tests | **0.1143 USD** (S2 hour 0.1008 + Service Bus hour 0.0135) | about 17 to 27 min **(verify)** |
| `broker -WithSample` | `hosting` environment (S2 databases `db1` and `app`, image built in Azure), two Service Bus namespaces (the tests' and the server's own) | the same, and the sample server with the broker becomes ready | **0.5359 USD** for one hour (two S2 databases 0.2016, sample server 0.108, registry day 0.167, Key Vault 0.03, two namespaces 0.027, migrate job) | about 25 to 45 min **(verify)** |
| `broker -SystemTests` | the same as `-WithSample` | plus LT-L3 and CH-15 against the sample with the broker | **1.2092 USD** for three hours: above the default budget, so pass `-BudgetUsd 1.60` deliberately | about 2 to 3 h |

### 23.3 The variables the tests read

| Variable | Tier | Value (not a secret unless said) |
|---|---|---|
| `MCPTASKS_SERVICEBUS_NAMESPACE` | broker | Fully qualified namespace of the **tests** (`serviceBus.namespace` in the secrets file), `<namespace>.servicebus.windows.net`; never the namespace of a running server |
| `MCPTASKS_SQLSERVER_CONNECTION` | broker | Connection string of database `db1` (**secret**: the SQL password): the fast subset and the `Broker=Real` tests run on it, as in the Azure fast tier; the system step gets the database `app` instead (CLD-025) |

The tests sign in with **your `az login`** (Azure CLI credential): there is no key and no connection string for
Service Bus, because local auth is off.

### 23.4 Use your own environment instead

`Start-AzureEnv.ps1` takes the same switch, so you can keep an environment and run the tests repeatedly:

```powershell
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -WithServiceBus                      # database profile + Service Bus
# the end of Start prints the load lines, for example:
$env:MCPTASKS_SERVICEBUS_NAMESPACE = (Get-Content -Raw -LiteralPath '<repo>\.secrets\azure-env-dev1.json' | ConvertFrom-Json).serviceBus.namespace
$env:MCPTASKS_SQLSERVER_CONNECTION = (Get-Content -Raw -LiteralPath '<repo>\.secrets\azure-env-dev1.json' | ConvertFrom-Json).databases[0].connectionString
.\eng\test-azure-fast.ps1 -Tier broker
.\eng\azure\Stop-AzureEnv.ps1 -Name dev1
```

| Switch of Start | Effect |
|---|---|
| `-WithServiceBus` | The Service Bus namespace of the tests with both queues and the data roles for you; provider `Microsoft.ServiceBus` is checked; tag `env-servicebus=on`. With `hosting` the sample server **runs with the broker** on a second namespace of its own (roles for the managed identity; `serviceBus.appNamespace` in the secrets file) |
| `-DataPrincipalId` | Your object id, when Start cannot read it from Microsoft Graph |

Hourly estimates (list prices): `-WithServiceBus` adds 0.0135 USD per hour to the `database` profile (0.0538 USD per
hour, 0.4306 USD for 8 h), with `hosting` 0.027 USD per hour (two namespaces).

**The settings of the sample server** (CLD-069), on the app and the `migrate` job: `Tasks__Provider` `sqlserver` and
`ConnectionStrings__Tasks` as always (`ConnectionStrings__TasksControl` is never set); with Service Bus
`ServiceBus__Namespace` (set = broker on) and `Sample__ManagedIdentityClientId` (the same managed identity as
`Sample__DataProtection__ManagedIdentityClientId`). The key ring stays in the SQL database, wrapped with the Key Vault
key.

### 23.5 Troubleshooting

| Message or symptom | Cause | Do |
|---|---|---|
| `Could not read your object id from Microsoft Graph` | Your tenant blocks Graph reads for your account | Pass `-DataPrincipalId <object id>` (from the portal, Microsoft Entra ID, your user) |
| `AuthorizationFailed ... roleAssignments/write` with `-WithServiceBus` | Contributor alone cannot write Azure role assignments | Ask for User Access Administrator or Role Based Access Control Administrator |
| `Unauthorized` from Service Bus in the first test | The new data role has not reached the data plane yet | Run again with a larger `-RoleWaitSeconds` (for example 600) |
| `MCPTASKS_SERVICEBUS_NAMESPACE is not set` from `test-azure-fast.ps1` | The variable was not loaded | Use the load lines of 23.4, or `Invoke-AzureTier.ps1` |
| The teardown reports leftovers | A deletion was still running | `.\eng\azure\Stop-AzureEnv.ps1 -Name <environment>` again; section 12 |

### 23.6 The authenticated sample in broker mode (last step of the tier)

`test-azure-fast.ps1 -Tier broker` ends with `tests/McpTasks.AuthenticatedSample.Tests` and
`--filter-trait "Broker=Real"` (CLD-076): two instances of the authenticated sample inside the test process, against the
real Service Bus and Azure SQL (about 49 tests; no Docker, no child process). It runs in **its own process**, after the
other steps, so nothing else uses the namespace's `leader` session or the database at that moment.

- **Database:** the same `db1` as the other steps. The test project resets it itself (drops every object and user schema),
  runs the sample's `migrate` and serves with its own contained user; it creates and drops no database. It is not a
  seventh database of a parity run.
- **Queue pair:** exactly one number from the pair set of that process. The step takes the first number of
  `MCPTASKS_SERVICEBUS_QUEUE_PAIRS` (the parity runner's fast stage: pair 1 of `1,2,3,4`); without the variable (the
  `Invoke-AzureTier.ps1` run) it uses the pair `work` and `signals`. The tests drain the pair when they finish. Your
  value of the variable is restored afterwards.
- **Rights:** the Data Sender and Data Receiver roles of the tier are enough (send, receive, sessions; the same identity
  already drains the pairs in the other steps); no Data Owner and no management right is needed.
  The tests use your `az login` (also for the drain).
- **Time:** about 1 to 2 minutes more; the estimates of 23.2 and 24.5 do not change (they count started hours).
- A failure in this step fails the tier like any other step.

## 24. Parity run: the same tests with and without the broker (Azure only)

Requirements: `docs/specs/cloud.md` CLD-073 to CLD-075. Both setups pass the three stages on Azure. The script passes
its dry runs and self-tests (`Test-AzureScripts.ps1`); no GitHub workflow runs it.

Two setups, the **same three stages**, so that their results can be compared side by side:

| Setup | Store | Instances the tests start | Sample server (inspector stage) |
|---|---|---|---|
| `sqlserver` | Azure SQL | polling mode (no broker) | polling |
| `broker` | Azure SQL | broker mode: the real Service Bus broker (the fixtures register it when `MCPTASKS_SERVICEBUS_NAMESPACE` is set) | with the broker on, on its own namespace |

### 24.1 Run it (one command per setup: create, test, always drop)

```powershell
az login
$env:MCPTASKS_AZURE_LOCATION = '<region>'
.\eng\azure\Invoke-AzureParity.ps1 -Tier sqlserver -DryRun   # prints every step and az command, creates nothing
.\eng\azure\Invoke-AzureParity.ps1 -Tier broker -DryRun
.\eng\azure\Invoke-AzureParity.ps1 -Tier sqlserver           # setup A
.\eng\azure\Invoke-AzureParity.ps1 -Tier broker              # setup B
```

Run the two setups one after the other, not at the same time: each needs the processes, the network and the browser
windows of your machine, and the inspector stage restarts the sample server.

Before you start, once: Node.js and the inspector tools (`eng/inspector-e2e/Install-InspectorE2E.ps1`, see
`eng/inspector-e2e/README.md`), Chrome, the Azure CLI extension `containerapp` (`az extension add --name containerapp`),
and a desktop session that stays awake for about 2.5 hours (the inspector opens visible browser windows). For `broker`
also the rights of section 23 (role assignments) and the provider `Microsoft.ServiceBus`.

### 24.2 What it does, in order

1. Prints the environment, the list-price estimate of one run (three started hours) and the stages, and **refuses to
   create anything above `-BudgetUsd`** (default 3.00). Without Node or the installed inspector tools it stops before
   anything is created.
2. Calls `Start-AzureEnv.ps1` with a fresh environment name (`p-sql-<6 random>` or `p-sb-<6 random>`, or `-Name`),
   expiry 4 h: profile `hosting`, five S2 test databases `db1` to `db5` plus `app` (6 databases, the maximum), the image
   built in Azure (or `-Image`); for `broker` also `-WithServiceBus`. Start shows the plan and asks `Create? (y/N)` unless
   `-Yes`, and waits until the sample's `/health/ready` answers 200.
3. `broker` only: waits `-RoleWaitSeconds` (default 120) for the new data roles **(verify the time)**.
4. **Stage 1, fast:** `eng/test-azure-fast.ps1 -Tier <setup>` on `db1` (the core unit tests and the SQL Server
   conformance suite; `broker` also the `Broker=Real` tests, `McpTasks.Durable.AzureServiceBus.Tests` and the authenticated sample tests, section 23).
5. **Stage 2, full:** `eng/azure/Invoke-AzureFullGroup.ps1 -GroupName <g> -NoBuild` for every group of
   `tests/McpTasks.Durable.SqlServer.Tests/azure-groups.json` (g1 to g4), **in parallel** like the `azure-full` jobs,
   each in its own process on its own database (`db2` to `db5`). A group that still runs after `-FullTimeoutMinutes`
   (default 90) is stopped and fails the stage.
6. **Stage 3, inspector:** `eng/inspector-e2e/Start-InspectorEnv.ps1 -Mode auto -Target azure -AzureEnv <environment>`
   with the failure scenario `restart` (revision restart), against the sample server. It reads the environment from the
   secrets file; nothing in it depends on the broker.
7. **Always**, also after a failed stage or Ctrl+C: stops any group process that still runs, restores your variables,
   runs `Stop-AzureEnv.ps1 -Name <environment> -Yes` (delete the group, purge the vault, delete the deployment record,
   verify that nothing is left) and prints the summary.

The run **stops at the first failed stage** (the later stages are reported as `skipped`). Exit 0 only when every stage
passed **and** nothing is left; otherwise it prints the Stop command to finish by hand.

Other parameters: `-Location`, `-Subscription`, `-Name`, `-Image`, `-DataPrincipalId <your object id>`, `-Yes`, `-DryRun`.

### 24.3 The variables of each test process

| Variable | Setup | Value |
|---|---|---|
| `MCPTASKS_SQLSERVER_CONNECTION` | both | Stage 1: `db1`; group `g<n>`: `db<n+1>` (**secret**: the SQL password; read from the secrets file into the process environment only, never printed) |
| `MCPTASKS_SERVICEBUS_NAMESPACE` | `broker` | The **tests'** namespace (`serviceBus.namespace`), never the sample server's own. In `sqlserver` the variable is **removed** from the test processes, so a value in your shell cannot switch a polling run into broker mode |
| `MCPTASKS_SERVICEBUS_QUEUE_PAIRS` | `broker` | A comma-separated set of queue pair numbers, disjoint for every process of the run: stage 1 `1,2,3,4`, `g1` `5,6,7`, `g2` `8,9,10`, `g3` `11,12,13`, `g4` `14,15,16`. A test process gives each concurrent broker deployment one pair (`work-<n>`, `signals-<n>`) of its set; the tests module owns how. `work` and `signals` stay for the `Broker=Real` and Service Bus tests, which run alone. Removed in `sqlserver` |

### 24.4 Logs and the summary

Everything goes to `TestResults/azure-parity/<environment>-<time>/` (gitignored): `fast.log`, `full-g1.log` to
`full-g4.log` (each with `.err`), `inspector.log` and `summary.txt`. The inspector's own report stays in
`eng/inspector-e2e/reports/<time>/` (`report.html`, `results.json`); the summary names it. The summary has one line per
stage: `passed`, `FAILED` or `skipped`, the seconds, the counts (tests: total, failed, succeeded, skipped, summed from
the test summaries of the log; inspector: passed and failed checks) and the log paths, then the teardown result.

### 24.5 Cost

| Setup | Creates | Estimate of one run (list prices, three started hours) |
|---|---|---|
| `sqlserver` | SQL server, six S2 databases, Container Apps environment, sample server (2 replicas), migrate job, Key Vault, registry | **2.3382 USD** (six S2 databases 1.815, sample server 0.324, registry day 0.167, Key Vault 0.03, migrate job 0.0022) |
| `broker` | the same and two Service Bus namespaces (the tests' and the sample server's own) | **2.4192 USD** (the same plus two namespaces for three hours, 0.081) |

The expected time is about 1.5 to 2.5 hours **(verify)**: Start with the image build about 15 to 25 min, stage 1 about
15 to 25 min, stage 2 about 15 to 30 min, stage 3 about 10 to 20 min with the restart scenario, the teardown about 10 to
20 min. Billing is per started hour, so the estimate counts three hours; the default budget of 3.00 USD fits both setups.
A run that takes longer bills more: watch the summary times, and keep the budget alert of section 9.

### 24.6 Troubleshooting

| Message or symptom | Cause | Do |
|---|---|---|
| `Prerequisites of the inspector stage not met` | Node is not on the PATH, or the inspector tools are not installed | Install Node, run `eng/inspector-e2e/Install-InspectorE2E.ps1` |
| `The estimate is above the budget` | Prices or `-BudgetUsd` changed | Re-check `deploy/azure/prices.json` for your region; raise `-BudgetUsd` deliberately |
| Stage 3 fails at once with `The Azure CLI extension "containerapp" is missing` or `/health/ready ... answered 403` | Extension missing, or your public address changed after Start | `eng/inspector-e2e/README.md`, "Troubleshooting (Azure)" |
| `Stage full failed (groups ...)` | One or more groups failed or ran past `-FullTimeoutMinutes` | Read `full-<group>.log` and `.err`; rerun one group against your own environment (section 20.4) |
| The teardown reports leftovers | A deletion was still running | `.\eng\azure\Stop-AzureEnv.ps1 -Name <environment>` again; section 12 |

## 25. Monitoring and alerting (optional)

The sample server exports its metrics and traces to Azure Monitor when it has the setting
`APPLICATIONINSIGHTS_CONNECTION_STRING` (REF-041). `deploy/azure/modules/monitoring.bicep` creates what receives them and
alerts on them (CLD-077 to CLD-080). What the metrics mean and which alerts are suggested is `docs/guides/monitoring.md`
(section "Suggested alerts").

### 25.1 What is deployed

Only with the `hosting` profile and only when asked for. **Default: off** for the on-demand environments (the cheap
`database` and `hosting` profiles, the CI runs, the broker tier), **on** for the parity run (`Invoke-AzureParity.ps1`,
the production-like tier: the same stages with and without the broker, so the metrics of a real run are collected).

| Resource | Name | Notes |
|---|---|---|
| Application Insights component | `appi-mcptasks` | workspace-based, on the Log Analytics workspace of the hosting (`log-mcptasks`, retention 30 days) |
| Container Apps secret | `appinsights-connection` | the connection string, wired by the template from the component, passed to the app as `APPLICATIONINSIGHTS_CONNECTION_STRING`; no value in any file, and not an output of `main.bicep` |
| Action group | `ag-mcptasks` | e-mail receivers from the parameter `alertEmails` (empty by default) |
| Nine scheduled query alert rules | `mcptasks-<id>` | on the table `AppMetrics` of the workspace; a severity and a description that says what to do and names `docs/guides/monitoring.md` |

Turn it on:

```powershell
.\eng\azure\Start-AzureEnv.ps1 -Name dev1 -Profile hosting -WithMonitoring -AlertEmails <your address>   # the address is yours, not in a file
```

For a deployment of your own: `deployMonitoring` (default `false`), `alertEmails` (default `[]`) and `alertRulesEnabled`
(default `true`; `false` deploys the rules disabled) of `deploy/azure/main.bicep`. Pass the same `deployMonitoring` in every
deployment of an environment (the scripts do). The resource provider `Microsoft.Insights` must be registered (section 3);
`Start-AzureEnv.ps1` checks it. With no address, the rules still fire and show in the Azure portal (Monitor, Alerts), and nobody
is mailed. Application Insights is deleted with the group; nothing needs a separate teardown.

### 25.2 The alerts

Thresholds, windows and the text of "what to do" are those of `docs/guides/monitoring.md` and section 12.1 of the
observability architecture, with the thresholds as template parameters where they depend on your load.

| Rule id | Severity | Condition (frequency / window) |
|---|---|---|
| `fence-watchdog` | 1 | `fence.events` with reason `watchdog`, any (5 min / 15 min) |
| `instance-dead` | 1 | `tasks.terminal` with reason `instance_dead`, any (15 min / 1 h) |
| `heartbeat-duration` | 2 | `heartbeat.duration` maximum above 1 s (5 min / 5 min) |
| `heartbeat-lateness` | 2 | `heartbeat.lateness` maximum above 2 s (5 min / 5 min) |
| `calls-rejected` | 2 | `calls.rejected` with reason `queue_wait` or `shed`, any (5 min / 10 min) |
| `queue-oldest-age` | 2 | `queue.oldest_age` above `admissionMaxWaitSeconds` (default 1800 s; set it to your `AdmissionMaxWait`) (5 min / 15 min) |
| `db-cleanup-debt` | 2 | `db.cleanup_debt` (SQL Server) above `cleanupDebtThreshold` (2 GB as bytes **(verify the unit)**) (5 min / 15 min) |
| `db-oldest-xact-age` | 2 | `db.oldest_xact_age` above 300 s (5 min / 10 min) |
| `cleaner-backlog` | 3 | `cleaner.backlog` above zero and rising in each quarter of an hour of the last hour (15 min / 1 h) |

**Not expressed**, and why:

- The DD-1 budget (share of `tasks.terminal` with reason `drained` or `instance_dead` above 0.5 % over 30 days): a log
  alert looks back at most two days, so a 30-day share cannot be a rule. Use the query of the guide in a workbook or a saved
  query over 30 days, or alert on the rule `instance-dead`.
- `tasks.terminal` reason `instance_dead` **without a matching drain restart**: the metrics cannot be matched to each
  other, so `instance-dead` fires on any such task, also next to a drain; compare `instance.restarts` cause `drain` by hand.
- p99 of `heartbeat.duration` and `heartbeat.lateness`: Application Insights stores a histogram as sum, minimum, maximum
  and count, no percentile. The rules use the **maximum** of the window, which is stricter than p99 and can fire on a
  single slow heartbeat.
- "Above zero for 10 minutes" and "growing for an hour" are approximated by the window of the rule (sum above zero in 10
  minutes; four quarter-hours, each higher than the one before).
- The attribute names (`reason`, `provider`) and the metric names in `AppMetrics` are those of the exported meter
  **(verify against a real workspace: query `AppMetrics | summarize count() by Name`)**; the unit of `db.cleanup_debt` has
  no declared unit and is assumed to be bytes for SQL Server.

### 25.3 Cost

List prices (`deploy/azure/prices.json`, entry `monitoring`, US East, **verify**):

| Item | Price | Estimate |
|---|---|---|
| Log search alert rules | 1.50 USD per rule and month at a frequency of 5 minutes or longer | nine rules: **13.50 USD a month**, about 0.0185 USD an hour; a 4 hour parity run about 0.08 USD |
| Telemetry ingestion (Log Analytics) | 2.30 USD per GB, first 5 GB a month free per billing account | the sample with a few instances is assumed to send well below 1 GB a month (at most about 2.30 USD, usually 0): check the table `Usage` of the workspace |
| Application Insights component, action group e-mail | no charge of its own; first 1 000 e-mails a month free | 0 |

The monitoring cost is usage-priced and is **not** part of the cost estimate of Start or the parity runner (their numbers,
for example 2.3382 and 2.4192 USD, are unchanged: the parity budget of 3.00 USD still holds with about 0.08 USD more).
Most of it is the alert rules, so an environment kept for a month costs about 13.50 USD more with monitoring on: drop it as
usual, or deploy it with `alertRulesEnabled` false (rules disabled are not billed as evaluations **(verify)**).

### 25.4 Rights

The role that creates the environment needs Contributor, as for the rest of the `hosting` profile (it writes
`Microsoft.Insights` resources in the group). No role assignment is added. The CI identity never deploys this module (its
custom role has no `Microsoft.Insights` action and none is added).

### 25.5 What is verified

Verified locally: `az bicep build` and `lint` of the templates, the self-tests (text scans of the template, the defaults, the
absence of an address, the rule list). On Azure the nine alert rules deploy, every query runs against the workspace under
load, and a forced threshold fired an alert. **Not verified:** a real dead instance, a real fence, the portal dashboards
and email delivery.

## 26. Load measurement of polling mode and broker mode (Azure only, unattended)

`eng/azure/Invoke-AzureLoadMeasure.ps1` (CLD-081 to CLD-083) compares the two modes of the sample server on Azure with one
command. It creates ONE `hosting` environment (the sample on SQL Server, one S2 database for the tasks, its own Service Bus
namespace, the image built in Azure), holds the app at 4 replicas, runs each cell once, collects the data, and always drops
the environment again, also after an error or Ctrl+C. Nothing runs in a GitHub workflow. The tier is S2 at most, so the
results apply to tiers up to S2.

### 26.1 Cells

A cell is `<mode>:<rate>`: mode `polling` (the app without `ServiceBus__Namespace`) or `broker` (the app with the namespace of
its own); rate `idle` (no load for `-IdleSeconds`, default 180) or `2`, `10`, `50` tasks per second for `-Seconds` (default
180). `-Cells all` (default) runs the eight cells in the order polling first, then broker; or give a list such as
`polling:50,broker:50`. A suffix `@N` (1 to 10) sets the replica count of a cell, for example `broker:idle@8` (default
`-Replicas`). Each cell runs once per run; repeat the run for more rounds. The mode or replica count is switched by a new
revision of the app (`az containerapp update`); the old revision's pods keep running and renewing their leases while they
drain (the replica list no longer shows them), so the script waits for `/health/ready` and the replica count, then until the
instance table of the app database shows exactly the expected number of alive and of active instances (at most 10 minutes,
else the run stops: such a measurement is invalid), then 20 s. Allow 6 minutes per switch. `results.md` shows the replicas,
the seconds waited, the alive instances at the start and end (a cell where they differ from the replica count is INVALID and
ends the run) and the heartbeat statements per cell, and the server side cancel-seen latency (client and Azure clocks
differ: compare the modes only).

Load (`eng/azure/Measure-LoadClient.py`, Python 3, standard library only): the tools `sleep` and `ask` of the sample, one
owner per task, 10 % cancels, 10 % answers (the `ask` tool), the rest 2 to 5 s, polling `tasks/get` every 0.3 s from your
machine through the public address of the app (your address is the one the firewall of the environment allows). Latencies
therefore include the internet path. The client stops at once when more than 20 % of the tasks are in error; the script
stops the cell when the database stays at 95 % of its tier for 45 s, and then the rest of the run.

### 26.2 Run it

```powershell
.\eng\azure\Invoke-AzureLoadMeasure.ps1 -Location <region> -DryRun          # the plan, the az commands, nothing is created
.\eng\azure\Invoke-AzureLoadMeasure.ps1 -Location <region> -Yes             # all eight cells, about 90 minutes
.\eng\azure\Invoke-AzureLoadMeasure.ps1 -Location <region> -Cells polling:50,broker:50 -Yes
```

You provide: your own `az login` (rights as for the broker tier, section 23), the providers of section 3, the region
(`-Location` or `MCPTASKS_AZURE_LOCATION`), optionally `-Subscription`, `-Image` (otherwise the image is built in Azure) and
`-DataPrincipalId` (when Microsoft Graph cannot be read), and Python 3 on the PATH. The first use of `az monitor
log-analytics query` may offer to install an Azure CLI extension: accept it, or the application log of the cells is
not collected (the rest is). Without `-Yes` the script refuses (`-DryRun` needs none).

| Parameter | Default | Meaning |
|---|---|---|
| `-MaxUsd` | 3.00 | spend cap: the list-price estimate of the started hours may not exceed it; refused before anything is created when the estimate for `-MaxMinutes` does, and no cell starts that would push the estimate over it |
| `-MaxMinutes` | 120 | time cap from the start of the run (creating the environment counts); no cell starts that, with its switch and the 15 minutes for collecting and dropping, would pass it; the cells must fit it at the start |
| `-Replicas` | 4 | minimum and maximum replicas of the app (the only setting changed from the defaults) |
| `-Seconds`, `-IdleSeconds` | 180, 180 | length of a loaded cell, length of an idle cell |
| `-RoleWaitSeconds`, `-CollectWaitSeconds` | 120, 300 | wait for the new data roles; wait for metrics and logs to arrive before they are read |
| `-OutDir`, `-LedgerPath` | `TestResults/azure-load-measure/<environment>-<time>`, `local-scripts/azure-cost-ledger.json` | results folder (gitignored); cost ledger |

The cost ledger entry (name, start, hourly rate, no end) is written BEFORE anything is created and closed in `finally`; a
ledger that cannot be written refuses the run. If the run is killed hard, the entry stays open and the sweeper and
`Show-AzureEnv.ps1` still show the environment.

### 26.3 What it collects

Under `-OutDir`: `results.md` (setup, workload, one row per cell, per replica, statements per type, warnings) and
`results.json`; under `raw/<cell>/`: the client's `tasks.csv` and `summary.json` (submit, pick-up, cancel, answer
delivery and read latencies, with percentiles and maximum, and every error), the query statistics of the database before
and after, the 15 s resource statistics of the database (CPU, data IO, log, memory, workers; DTU is the largest of the
three percentages), the Azure Monitor metrics of the database (CPU, DTU, connections, deadlocks, workers), of the app per
replica (CPU in nano-cores, working set, requests) and, for broker cells, of the Service Bus namespace (messages in and
out, requests, throttled requests, server errors, active messages per queue, send latency), and the full text of every
warning or error line of the application log in the cell window. Metrics that Azure refuses are left out and the table shows
a dash. The files can hold resource names and the subscription id: keep them out of the repository (the folder is
gitignored). No password is written there.

### 26.4 What it costs (estimate, list prices of `prices.json`)

The environment costs about **0.45 USD per hour** while it runs (two S2 databases, the app on 4 replicas, two Service
Bus namespaces; the Consumption-only Container Apps environment has no fee of its own) plus about **0.19 USD once** (registry day, Key Vault operations, the
migrate job); the bill counts started hours. Per cell, as its share of the hourly rate: **0.02 USD** for a 180 s cell,
**0.04 USD** with the 2 minutes of switching and settling. The default run of eight cells takes about 80 minutes, so two
started hours: **about 1.09 USD**; the time cap of 120 minutes costs the same, and the default spend cap of 3.00 USD leaves
room for a longer run (3 hours: 1.53 USD). The estimate does not count the build in Azure (about 0.03 USD) or the Service
Bus operations beyond the included 13 million. The real bill arrives hours later.

### 26.5 If something is left

The script ends with exit code 1 and the command `Stop-AzureEnv.ps1 -Name <environment>` when the teardown did not finish
clean. Run it, then `Show-AzureEnv.ps1`; the hourly sweeper deletes an expired environment after its grace period (section
20.9) if the CI identity is in the same subscription.

### 26.6 What is verified

Verified locally: the cell list, the caps, the teardown on error and on a failing start, the ledger order, the dry run and
the absence of credentials in its output (`Test-AzureScripts.ps1`). The runner has run on Azure and its cells complete
without errors; before each cell it waits on the database until the instances of the latest revision equal the replica
count, because replicas of the old revision keep running for the termination grace period and would otherwise be counted.
A single client PC cannot sustain very high task rates. The cost numbers above are list-price estimates, not a bill.

## 27. Scale to zero (optional, SQL Server only)

`Start-AzureEnv.ps1 -Name <name> -Profile scale-to-zero` (CLD-084 to CLD-092) creates the `hosting` environment in a form
that costs almost nothing while nobody uses it: the sample server runs with ZERO replicas when idle, and the Azure SQL
database pauses. It is still the on-demand developer environment of section 20 (tags, expiry reminder, the sweeper,
`Stop-AzureEnv.ps1`), not a production template. It works with SQL Server only (PostgreSQL never runs in Azure).

### 27.1 What scales to zero and what does not

| Part | While idle |
|---|---|
| The sample server (Container Apps) | 0 replicas. A client call wakes it. At most **1 replica** ever runs |
| The task database | A serverless Azure SQL database (`GP_S_Gen5_1`, minimum 0.5 vCore, auto-pause after 15 minutes). Paused = storage only; the next connection resumes it |
| The SQL server, the Key Vault, the managed identity, the Container Apps environment | Exist and are not billed by use (the SQL server itself and the environment cost nothing by themselves) |
| The busy-marker Storage account | Exists (a few cents a month, not counted in the estimate) |
| The container registry (no `-Image`) | Exists and is billed per day (see 27.3) |

Nothing polls the database for scaling. The usual queue-depth rule (`-EnableQueueScaling`, the KEDA `mssql` rule) queries
the database about every 30 seconds and would keep it awake, so the profile never creates it and the script refuses the
switch. The profile also refuses `-WithBoard` (the board reads the database and would keep it awake), `-WithMonitoring`
and `-WithServiceBus` (fixed monthly or hourly costs), and `-Databases` (there is only the database `app`).

### 27.2 How it works

- **Wake up.** An explicit HTTP scale rule (10 concurrent requests) wakes the app on a client call.
- **Stay up while work runs.** The sample server sends one message every 30 seconds (lifetime 90 seconds) to the queue
  `busy` of the Storage account while it has running tasks, **waiting tasks (waiting for input count as busy)** or queued
  tasks. A queue scale rule (`queueLength` 5, the managed identity signs in, no key) keeps one replica while messages
  exist. The scaler reads only the approximate message count, and Azure Storage removes expired messages lazily, so the
  count could stay above zero for a very long time: the sample therefore clears the queue whenever it is idle (REF-050).
  Clearing is per queue, which is why the profile runs **at most one replica**: with more, an idle replica could clear a busy
  replica's message (and Azure cannot choose which replica a scale-in removes, so it could stop a busy one). The identity has
  the role **Storage Queue Data Contributor** (it sends and clears) at the account; shared key access is off.
- **A paused database.** The server waits up to 120 seconds for the database to answer before it serves
  (`Sample__DatabaseWaitSeconds`, REF-043 to REF-045), and the startup probe allows 300 seconds. The first call after a
  pause can therefore be slow.
- **Tasks that need input.** A task waiting for input keeps the replica (and so the database) up while it waits, exactly
  like a running task. Input that arrives after the app has scaled in wakes it with a call like any other.

### 27.3 What it costs (estimates, list prices of `prices.json`; a bill differs)

The plan that `Start-AzureEnv.ps1` prints shows both figures before anything is created.

- **Active:** about 0.31 USD per hour (the serverless database counted active the whole time at 0.5 vCore, plus one
  replica of 0.5 vCPU and 1 GiB). This is the upper bound: a paused database and a stopped replica cost nothing for compute.
- **Idle, per month:** about 0.23 USD for the 2 GB of database storage, plus about 5 USD for the Basic container registry
  (30 days at 0.167 USD) when the image is built in Azure. With **`-Image <external image>`** no registry exists, so the
  idle figure is the 0.23 USD alone; the registry is the main idle cost of the default route.
- Drop the environment with `Stop-AzureEnv.ps1` when you are done: the idle figures are still a monthly cost.

### 27.4 What was measured (one environment, current state)

These are measurements of one run, not guarantees: region Canada East, serverless `GP_S_Gen5_1` with auto-pause 15
minutes, Consumption environment, one replica at most.

- A task of 420 seconds sent with no other call: the replica stayed up the whole time (past the 5 minute scale-in delay)
  and the task completed.
- The replica went to zero about 6 minutes after the task ended (the platform cool-down of 300 seconds plus the 30 second
  poll of the scaler).
- The database showed *Paused* about 20 minutes after the replica reached zero (15 minutes of auto-pause plus status lag).
- First call from idle (app at zero, database paused): the reply took 27.4 seconds (HTTP 200) and the task finished 28.7
  seconds after the call. The database part depends on the resume: Azure documents up to about 1 to 2 minutes for a paused
  serverless database, so plan for that.
- The role check: the scaler's read worked with the Reader role and sending with the Sender role; clearing with
  Contributor worked (the replica scaled in).

### 27.5 Copy it into your own server

The marker and the wait are plain code of the sample server (`samples/McpTasks.Sample.Server/`), written to be copied:

- **Busy marker:** `BusyMarker.cs` (the rule: running, waiting or queued tasks > 0) and `BusyMarkerService.cs` (a hosted
  service: after 5 seconds, then every 30 seconds, send one message with a lifetime of 90 seconds when busy, clear the queue
  when idle), REF-046 to REF-051. It uses only in-process metrics (no database access) and the settings
  `Sample__BusyMarker__StorageAccount` and `Sample__BusyMarker__QueueName`. The queue and the roles are created by the
  infrastructure (`deploy/azure/modules/storage-queue.bicep`), never by the app.
- **Database wait:** `DatabaseWait.cs`, REF-043 to REF-045: before the server starts listening, retry a trivial query
  (2 seconds, doubling, at most 15 seconds apart) for up to `Sample__DatabaseWaitSeconds`; do not run it for `migrate` or
  `prestop`.
- **Infrastructure to copy:** the scale rules and the 300 second startup probe in `deploy/azure/modules/container-apps.bicep`
  (the app resource needs API version 2025-01-01, because the scale rule `identity` is rejected by 2024-03-01), the serverless
  parameters in `deploy/azure/modules/sql-databases.bicep` and the account in `deploy/azure/modules/storage-queue.bicep`.

### 27.6 What is verified

Verified locally: the templates and their text (rules, never the `mssql` rule, replicas, settings, probe, account flags,
role, serverless properties), the refusals, the plan and the estimate figures (`Test-AzureScripts.ps1`). Verified on Azure
with the figures of 27.4: scale-in after work, wake-up from idle with a paused database, the queue rule with the
identity, and clearing with the Contributor role.
