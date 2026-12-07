# Working with Claude Code in this repo

The repository is split into **modules** so that one Claude Code session works on one part with only
the documentation and code that part needs. Module map: `.claude/modules.json`.

## Start a session

```bash
MCPTASKS_MODULE=storage claude          # macOS / Linux / Git Bash
$env:MCPTASKS_MODULE='storage'; claude  # PowerShell
claude                                  # repo-level session (architecture, build, .claude/)
MCPTASKS_MODULE='*' claude              # maintainer override: no enforcement
```

At start, a hook tells Claude its module, its start file, what it may edit, and any open change
requests addressed to it. Claude then reads only its start file; everything else is pulled in when a
task needs it.

Requires Node.js on the PATH (the hook is a small Node script; no packages).

## Module subagents

A repo-level session can run a module step as a subagent instead of a separate session. Each module
has an agent definition in `.claude/agents/<module>.md`; the hook scopes a subagent by its agent
name, with the same write ownership and black-box rules. Run them one at a time: they share one
working tree (two may run together only when one does not build .NET code and they own different files).

A new module is added in three places: its entry in `.claude/modules.json` (owned paths), its agent file
`.claude/agents/<module>.md`, and its start file (the `CLAUDE.md` named in `start`, which the module
agent creates itself because the scope hook makes it read-only for every other session). Agent types
are read when a session starts, so a module added during a session may not be launchable at once; in that
case a general-purpose agent can stand in only while the module's entry is absent from `modules.json`
(its files are then unowned), and the entry is restored afterwards. The `cloud` module (Azure Bicep,
GitHub Actions, cloud test scripts) never touches Azure or GitHub: it validates locally and writes
`deploy/azure/SETUP.md`, the guide for running things in Azure.

## Parallel sessions

Run modules in parallel in separate git worktrees so they never share a working tree:

```bash
git worktree add ../mcptasks-storage -b storage/claim-batch
cd ../mcptasks-storage && MCPTASKS_MODULE=storage claude
```

Merge each module branch on its own. Module boundaries make conflicts rare; contract changes go
first.

## How context stays small

| Mechanism | What it does |
|---|---|
| Root `CLAUDE.md` | Short map and rules; no `@imports` (imports load eagerly). |
| Module `CLAUDE.md` | Loaded when Claude touches that folder; lists exactly which spec, contracts and architecture sections the module needs. |
| `.claude/rules/*.md` | Conventions with `paths:` frontmatter — C# rules load only when a `.cs` file is touched, SQL rules only in `Dialect/` / `Schema/`, etc. |
| Split docs | Architecture is one file per section; decisions one file each; specs one per module. |
| Skills | `contract-change`, `implement-requirement`, `spec-to-tests` load only when relevant. |
| Deny rule | The original PDF is unreadable to Claude (`settings.json`), so it is never loaded by accident. |

## What is enforced, and how hard

The hook (`.claude/hooks/scope.mjs`, PreToolUse) checks file tools:

| Rule | Enforced on | Not enforced on |
|---|---|---|
| A module session edits only its own paths + `docs/change-requests/` + `docs/contracts.md` | Edit, Write, MultiEdit, NotebookEdit | Writes made through a shell |
| A repo-level session cannot edit module files | same | same |
| Test sessions (`tests`, `conformance`, `system-tests`) cannot read `src/` or `samples/` except `Contracts/`, `PublicAPI.*.txt`, `*.csproj`, `CLAUDE.md`, sample READMEs | Read, Grep, and Bash or PowerShell commands that read files (`cat`, `grep`, `rg`, `sed`, `git show`, …) with a hidden path | Clever shell commands, Glob (file names only) |

It is a guard-rail for honest sessions, not a sandbox, and it fails open on internal errors. The
compiler adds one hard boundary: `McpTasks.Conformance` has no `InternalsVisibleTo`, so it can only
use the public API.

## Typical flows

- **Implement:** `MCPTASKS_MODULE=execution claude` → "implement EXE-020…023".
- **Test:** `MCPTASKS_MODULE=tests claude` → "write unit tests for EXE-020…023".
- **Contract change across modules:** the consumer files `docs/change-requests/storage--<slug>.md`;
  a `storage` session applies it, updates spec and registry, closes the request.
- **Architecture or decision change:** repo-level session; then file change requests for the specs
  that must follow.

## Changing the module map

Edit `.claude/modules.json` in a repo-level session. Keep `owns` globs disjoint: every file has at
most one owner. Add the module's start `CLAUDE.md`, spec and a row in the root `CLAUDE.md` table.
