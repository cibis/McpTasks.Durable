---
paths:
  - "tests/**"
  - "src/McpTasks.Conformance/**"
---

# Tests (black-box)

- Write tests from `docs/specs/*.md` and `Contracts/` only. The implementation is hidden on purpose;
  a test that needs implementation knowledge means the spec is incomplete — file a change request to
  the spec owner.
- Every test carries `[Trait("Req", "<ID>")]` (one per requirement covered). System tests also carry
  `[Trait("Category", "System")]` and `[Trait("Scenario", "CH-nn" | "LT-Ln")]`.
- Name: `<Behaviour>_<Condition>_<Expected>`; one behaviour per test.
- No sleeps for timing. Unit tests use a fake `TimeProvider`; integration tests shorten timers while
  keeping the guardrail ratios valid (HST-011).
- Provider-dependent tests run on PostgreSQL **and** SQL Server with the same assertions.
- Unit test folders mirror modules: `tests/McpTasks.Durable.Tests/<Module>/`.
