---
paths:
  - "docs/specs/**"
---

# Writing specs

- One row per testable requirement: `| ID | Requirement | Source | Verified by |`.
- IDs are permanent. Append new IDs; never renumber; withdraw with ~~strikethrough~~.
- MUST / MUST NOT / SHOULD. Name the option and its default. No implementation detail (class
  names, algorithms) unless it is the observable contract.
- Cite the architecture section or decision in Source. If the architecture disagrees, the spec
  wins — file `repo--<slug>.md` to fix the architecture doc.
- Mark rows that depend on an open question as **Open Qn**.
