# DD-2 · Lost work fails; no automatic retry or resume

## Decision
When an instance is lost, drained or fenced, every task it was running moves to `finished_tasks` as
`failed` with `instance_dead`, `drained` or `fenced`. Nothing is put back in the queue.

## Why
Safe retry needs idempotent side effects, attempt fencing, a retry budget and a poison-task path;
resume needs versioned checkpoints. With rare restarts they protect very few tasks.

## Consequences
A task is claimed at most once, so fencing writes by `instance_id` is enough. Clients decide whether
to resubmit; `terminal_reason` separates infrastructure failures from tool errors.

## Revisit when
The DD-1 triggers fire, or clients routinely resubmit failed tasks by hand.
