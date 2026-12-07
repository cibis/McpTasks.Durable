# Module specifications

One file per module. A spec says **what** the module must do, in testable statements with stable
IDs. The architecture docs say **why**; a spec links to them but must be enough on its own to write
tests from.

| Spec | Module scope id | Prefix |
|---|---|---|
| [hosting.md](hosting.md) | `hosting` | HST |
| [protocol.md](protocol.md) | `protocol` | PRO |
| [storage.md](storage.md) | `storage` | STO |
| [execution.md](execution.md) | `execution` | EXE |
| [control-plane.md](control-plane.md) | `control-plane` | CTL |
| [telemetry.md](telemetry.md) | `telemetry` | TEL |
| [postgresql.md](postgresql.md) | `postgresql` | PG |
| [sqlserver.md](sqlserver.md) | `sqlserver` | SQL |
| [conformance.md](conformance.md) | `conformance` | CNF |
| [reference.md](reference.md) | `reference` | REF |
| [cloud.md](cloud.md) | `cloud` | CLD |

System-level scenarios (chaos `CH-nn`, load `LT-Ln`) are specified in
[`../architecture/13-test-matrix.md`](../architecture/13-test-matrix.md).

## Format

Each requirement is one table row:

| Column | Meaning |
|---|---|
| ID | `PREFIX-nnn`. Never reused, never renumbered. Withdrawn IDs stay with ~~strikethrough~~. |
| Requirement | One testable statement. **MUST** / **MUST NOT** / **SHOULD**. Defaults name the option. |
| Source | Architecture section (`§6.3`) or decision (`DD-8`). |
| Verified by | `unit`, `provider`, `conformance`, or a system test ID (`CH-04`, `LT-L2`). |

Rows marked **Open** depend on a question in
[`../architecture/15-open-questions.md`](../architecture/15-open-questions.md); do not implement or
test them as written until the question is closed.

## Rules

- A spec is owned by its module. Only that module's session edits it. Anyone else files a change
  request in [`../change-requests/`](../change-requests/README.md).
- Tests cite IDs: `[Trait("Req", "STO-005")]`. A requirement without a test is a gap; a test without
  a requirement is a question for the spec owner.
- A behaviour change updates the spec **in the same change** as the code.
