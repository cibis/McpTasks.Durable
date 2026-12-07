# DD-11 · No Kubernetes support and no shipped dashboards

## Decision
The project does not support Kubernetes (no chart, no scale-in job) and ships no dashboards or alert rule files.
Deployment references are Docker Compose and the Azure environment (Container Apps); the library stays platform
neutral (health checks, `prestop`, grace period, shared key ring).

## Why
Nobody who runs this project plans to deploy it on Kubernetes, and no particular monitoring product is assumed.
Placeholders and requirements for both promised work that was not going to be done.

## Consequences
The two placeholder folders under `deploy/` are removed; REF-004, REF-005 and TEL-009 are removed (ids not reused).
The metrics (`docs/specs/telemetry.md`) and the alert conditions of §12 stay as vendor-neutral guidance; whoever
operates the server wires them into the monitoring they have. Q8 is closed.

## Revisit when
A user needs a Kubernetes reference or ready-made dashboards.
