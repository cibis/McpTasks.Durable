# DD-5 · In-process execution only

## Decision
Tools run in the claiming instance's process. No executor abstraction, no Durable Task Framework or
Temporal adapter.

## Revisit when
Long, multi-step work appears that must continue exactly where it stopped after a restart.
