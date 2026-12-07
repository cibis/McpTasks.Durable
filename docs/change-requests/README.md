# Change requests

The shared inbox between modules. Any session (any module, tests included) may create a file here;
only the **target module's** session acts on it.

Use it when you need something you do not own:

- a change to another module's contract (`Contracts/`),
- a change or clarification to another module's spec (`docs/specs/<module>.md`),
- a repo-level change (build files, `.claude/`, architecture docs) — target `repo`.

## How

1. Copy [`TEMPLATE.md`](TEMPLATE.md) to `<target-module>--<short-slug>.md`
   (e.g. `storage--claim-returns-tool-version.md`).
2. Fill it in. Keep working against the current contract; do not edit the target's files.
3. The target module's session sees pending requests at session start, decides, changes its
   contract/spec, and sets **Status** to `done` or `declined` with a one-line reason.
4. Done/declined requests are deleted (git history keeps them).

An issue that is only watched belongs in [`../known-issues.md`](../known-issues.md).
