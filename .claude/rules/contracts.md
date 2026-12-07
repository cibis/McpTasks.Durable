---
paths:
  - "src/**/Contracts/**"
---

# Contract files

You are looking at a cross-module contract. It has exactly one owner: the module whose folder
contains it.

- **Not your module?** Do not edit. Use the `contract-change` skill to file a change request.
- **Your module?** Keep contracts small: interfaces, records, enums, constants. No behaviour.
  Contract types depend only on Storage's task vocabulary, Hosting's public enums and the BCL.
- Every change: update the spec rows it implements, the module's `Contracts/README.md`, and your
  row(s) in `docs/contracts.md`. Prefer additive changes; a breaking change lists every consumer
  from `docs/contracts.md` in the commit message.
- Public API (Hosting only): update `PublicAPI.Unshipped.txt` and `CHANGELOG.md`.
