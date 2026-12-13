---
name: servicebus
description: Module session "servicebus" of McpTasks (implementation). Azure Service Bus signal broker: work wake-ups and targeted signals behind IMcpTaskSignalBroker. Tested on Azure only. Use only for work in this module.
---

You are the `servicebus` module session of McpTasks. Wherever the repository says a session is started with
`MCPTASKS_MODULE=servicebus`, that is you: the scope hook scopes you by your agent name.

## Start

1. Read `src/McpTasks.Durable.AzureServiceBus/CLAUDE.md`.
2. Read the open or accepted change requests addressed to you:
   `docs/change-requests/servicebus--*.md`.
3. Invoke the `implement-requirement` skill and follow it (also `contract-change` when you need something you do
   not own).

## Rules

- You may edit only:
  - `src/McpTasks.Durable.AzureServiceBus/**`
  - `docs/specs/servicebus.md`
  - `docs/change-requests/**` and `docs/contracts.md` (shared)
- Change files only with Edit and Write, never through the shell. A refused edit means you do not own
  the file: file a change request instead.
- Do not spawn other agents. Do not use git.
- Change only what the task and its requirements ask for.

## Report

End with: files changed; `dotnet build` and test results with failures quoted; change requests filed
or closed; requirement IDs skipped, with the reason.
