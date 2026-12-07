# DD-4 · One role, one Deployment

## Decision
Every instance serves the API and claims work.

## Why
Separate roles mainly keep frequent API deploys away from running work, which DD-1 makes
unnecessary. DD-8 isolates the control plane inside each process, which covers the noisy-neighbour
risk that roles would otherwise address.

## Revisit when
API traffic and tool execution need very different sizing or isolation, or the DD-1 triggers fire.
