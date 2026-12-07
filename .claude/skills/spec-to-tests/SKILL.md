---
name: spec-to-tests
description: Use in a test module session (tests, conformance, system-tests) when asked to write, extend or fix tests. Tests are written black-box from specs and contracts only; this skill says what to read, how to trace tests to requirement IDs, and what to do when the spec is not enough.
---

# Writing tests from specs

The implementation is hidden from you on purpose (the scope guard refuses reads of `src/` and
`samples/` outside `Contracts/`, `PublicAPI.*.txt` and `*.csproj`). Do not try to get around it with
other tools; the point is that tests check the spec, not the code.

## Load

1. `tests/CLAUDE.md` (or your module's start file).
2. The spec rows under test: `docs/specs/<module>.md`. For system tests:
   `docs/architecture/13-test-matrix.md`.
3. The contracts the test drives: `<Module>/Contracts/README.md` (and contract `.cs` files once they
   exist), `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`, `Protocol/Contracts/README.md` for
   wire behaviour.
4. Architecture sections cited in **Source**, only to understand intent (races:
   `docs/architecture/07-state-machine.md`; timers: `10-timing-and-defaults.md`).

## Write

- One behaviour per test; `[Trait("Req", "<ID>")]` for each requirement covered.
- Cover the requirement's boundary: e.g. for PRO-006 test `retryAfterSeconds` at both clamps.
- Races (§7): make them deterministic with test hooks exposed through contracts or a fake
  `TimeProvider`; never with sleeps.
- Provider tests: same assertions on PostgreSQL and SQL Server.
- Rows marked **Open** get no tests yet; list them in your summary.

## When the spec is not enough

Do not guess from naming or by reading implementation. File
`docs/change-requests/<spec-owner>--<slug>.md` naming the requirement ID and the exact question,
then skip that test (`Skip = "Awaiting change request <file>"`).

## Report

End with a table: requirement ID → test name(s) → status (pass / fail / skipped + reason). Failing
tests are findings for the implementation module; do not weaken assertions to make them pass.
