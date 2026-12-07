---
name: implement-requirement
description: Use in an implementation module session (hosting, protocol, storage, execution, control-plane, telemetry, postgresql, sqlserver, reference) when asked to implement, change or fix behaviour identified by requirement IDs or by a spec section. Defines what to load, in which order, and what "done" means.
---

# Implementing a requirement

## Load, in this order, and stop as soon as you have enough

1. Your module's `CLAUDE.md` (start file) — already read at session start.
2. The spec rows you are implementing in `docs/specs/<module>.md`. Read the whole spec only if the
   task names no IDs.
3. `Contracts/README.md` (or contract files) of each module your module consumes — listed in your
   `CLAUDE.md`. Never open another module's implementation files.
4. The architecture section in the row's **Source** column, only if the requirement alone does not
   tell you how (e.g. the exact SQL of the claim is in `docs/architecture/06-flows/6.3-instance-loop.md`).
5. Timers and defaults: `docs/architecture/10-timing-and-defaults.md`.

## Do

- Change only files your module owns (the guard enforces it).
- If the requirement is wrong, ambiguous or conflicts with another module's contract: stop, and
  either fix your own spec (you own it) or file a change request (`contract-change` skill).
- Keep the change to the requirement; no speculative extension points (DD-3).
- Cite the requirement ID in XML docs of the members that implement it.

## Done means

- `dotnet build` passes with warnings as errors.
- Tests citing these IDs pass: `dotnet test --filter-trait "Req=<ID>"`. Tests are owned by the test
  modules; you do not write them. If none exist yet, say so in your summary. If one fails and you
  believe the test is wrong, file `tests--<slug>.md` (or `conformance--…`, `system-tests--…`) and
  explain why, citing the spec row.
- The spec rows still describe what the code does (update them in the same change if not).
