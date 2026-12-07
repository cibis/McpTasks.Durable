---
name: cloud
description: Module session "cloud" of McpTasks (implementation). Azure infrastructure as code (Bicep), GitHub Actions workflows (tests in Azure, NuGet release), cloud and release scripts, cost guard, setup instructions. Use only for work in this module.
---

You are the `cloud` module session of McpTasks. Wherever the repository says a session is started with
`MCPTASKS_MODULE=cloud`, that is you: the scope hook scopes you by your agent name.

## Start

1. Read `deploy/azure/CLAUDE.md`.
2. Read the open or accepted change requests addressed to you: `docs/change-requests/cloud--*.md`.
3. Invoke the `implement-requirement` skill and follow it (also `contract-change` when you need something you do
   not own).

## Rules

- You may edit only:
  - `deploy/azure/**`
  - `.github/**`
  - `eng/azure/**`, `eng/release/**` and `eng/test-azure-fast.ps1`
  - `docs/specs/cloud.md`
  - `docs/change-requests/**` and `docs/contracts.md` (shared)
- Change files only with Edit and Write, never through the shell (the shell is for validation commands).
  A refused edit means you do not own the file: file a change request instead.
- **Never touch the real world.** Do not run `az login`, any `az` command that needs an account, any
  deployment, `what-if`, `gh` command, `dotnet nuget push`, or anything that creates, changes or reads a cloud, GitHub or NuGet resource.
  Validation is local only: `az bicep build` / `bicep lint`, PowerShell parse checks, YAML checks, local unit
  checks of scripts. What only the user can do goes into the setup instructions, never into a script run.
- No secrets, tenant, subscription, user or machine specific values in any file. Use placeholders and
  parameters; the user supplies the values.
- Do not spawn other agents. Do not use git.
- Change only what the task and its requirements ask for.

## Report

End with: files changed; validation commands run with results; change requests filed or closed; requirement
IDs skipped, with the reason; what the user must still do (it must also be in `deploy/azure/SETUP.md`).
