# 7 Task state machine and precedence

```
active_tasks (operational)
   queued ──claim──► working ──asks──► input_required
 (clients see          (owned by one      (held in memory)
  "working")            instance)  ◄──answer + free slot──┘

finished_tasks (terminal, reached only by the move)
   completed            failed                                         cancelled
   (result)             tool_error · instance_dead · drained ·         (tasks/cancel)
                        fenced · ttl · input_timeout
```

Non-terminal states live in `active_tasks`; **there is no transition back to `queued`**. Every
terminal state is reached by the same move, and `terminal_reason` refines `failed`. Queued and
waiting tasks can also be cancelled or fail (ttl, instance lost, drain, fence, input timeout).

The database enforces precedence: **whoever deletes the row from `active_tasks` ends the task**, and
every non-terminal change is conditional on the state and owner it expects.

| Race | Outcome | Why |
|---|---|---|
| Two instances claim at the same moment | Each gets different tasks | `SKIP LOCKED`: a locked row is skipped, never taken twice. |
| Claim races the reaper marking the claimer dead | Reaper sees the claim | The claim holds a share lock on its own active row; the reaper's update waits, then the sweep finds the claimed tasks. |
| Cancel while the task is queued | `cancelled` | Nobody runs it; the move is the whole operation. |
| Cancel while the owner writes the result | First commit wins | If the result wins, `tasks/cancel` is still acknowledged and the task stays completed. |
| Cancel for a task whose owner is dead but not yet reaped | `cancelled` | The client asked to stop; the cancel's move comes first. |
| Reaper fails a task, then a late write arrives from its paused owner | `failed` (`instance_dead`) | The write includes `instance_id = @me` and matches no row. |
| Answer arrives while the task is being cancelled | First commit wins | The answer is stored only if the task is still active; the cascade removes it otherwise. |
| Answer arrives while the instance has no free slot | Delivered when a slot frees | Delivery waits; answered tasks go before new claims (L6). |
| Drain deadline while a tool is finishing | First commit wins | The drain move follows `Cancel()`; only a tool that returned before its token was cancelled keeps its result (EXE-034, DD-9). |
| `MaxInputWait` passes as the answer arrives | First commit wins | The timeout is a move; the answer only writes to a row that still exists. |
| TTL expires on a queued, running or waiting task | `failed` (`ttl`) | Admission by estimated wait makes this rare for queued tasks. |
| Final move fails during a database blip | `completed`, or `fenced` | Retried until the fence deadline (§6.7). |
