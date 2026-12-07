---
name: contract-change
description: Use when a task needs a change to a cross-module contract (any Contracts/ folder, PublicAPI files, the schema) or to a spec or file your module session does not own — including when the scope guard refused an edit. Decides whether you may change it yourself or must file a change request.
---

# Changing a contract

## 1. Find the owner

Look up the file or contract in `docs/contracts.md` (or match the path against `owns` in
`.claude/modules.json`). Your scope is in the session-start message (`MCPTASKS_MODULE`).

## 2a. You are not the owner → file a change request

1. Copy `docs/change-requests/TEMPLATE.md` to `docs/change-requests/<owner>--<short-slug>.md`
   (`repo` as owner for repo-level files).
2. Fill in Need, Proposal (smallest change that works), Impact. Cite requirement IDs.
3. Continue your task against the **current** contract. If you are blocked, stop and tell the user
   which request blocks you. Never edit the owner's files, never copy the contract locally to
   change it, never work around it with reflection or casts.

## 2b. You are the owner → change it

1. Check pending requests addressed to you (listed at session start) — handle related ones together.
2. Prefer additive changes (new member, new overload, new enum value at the end).
3. In one change: update `Contracts/` (once code exists), `Contracts/README.md`, the spec rows in
   `docs/specs/<module>.md`, your row(s) in `docs/contracts.md`.
4. Breaking change: list every consumer module from `docs/contracts.md`, and file a
   `<consumer>--adapt-to-<slug>.md` request for each one whose code must change.
5. Public API (hosting): update `PublicAPI.Unshipped.txt` and `CHANGELOG.md`.
6. Close the requests you handled: set **Status** to `done` or `declined` and fill in Decision.
