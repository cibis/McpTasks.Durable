# DD-1 · Not engineered for numerous deployments per day

## Decision
v1.4 is designed for rare restarts. A task running when its instance stops gets the drain window to
finish; if it does not, it fails with `terminal_reason = drained`. Nothing is moved, retried or
resumed.

## Cost
With steady arrivals, an instance restart fails the tasks on that instance that started within (d − g) before
it, where d is task duration including input waits and g the drain window. Across a fleet of N instances
with R instance restarts a day:

```
failed share ≈ R × max(0, d − g) / (N × 86 400 s) = E × max(0, d − g) / 86 400 s
```

E = R / N is the number of **fleet-equivalent restarts** a day. A rolling restart of the whole fleet
counts as E = 1; one instance removed by scale-in counts as 1/N. (Leaving N out would overstate the
share by a factor of N.)

| Fleet-equivalent restarts | 5-min tasks | 30-min tasks | 1-hour tasks |
|---|---|---|---|
| 1 a month | 0 % | ≈ 0.06 % | ≈ 0.13 % |
| 1 a week (expected) | 0 % | ≈ 0.25 % | ≈ 0.55 % |
| 1 a day | 0 % | ≈ 1.7 % | ≈ 3.8 % |

Drain window g ≈ 5 min (default 330 s grace). Tasks shorter than the drain window never fail.
At one rollout a week, hour-long tasks stay near the 0.5 % budget.

## Consequences
Queued tasks are unaffected. Tasks waiting on a human count as running; `MaxInputWait` bounds them.
Configuration changes, node drains, cluster upgrades, spot interruptions and scale-in all count
toward R. Scale-in follows the rule in §11.3, so it adds nothing to E when tasks fit the drain window.

## Revisit when
Tasks ending as `drained` or `instance_dead` exceed the budget (suggested 0.5 % over 30 days); E
reaches about one a day; spot nodes are adopted; or p95 task duration including waits passes ~30 min.
Then add, in this order: `[Retryable]` requeue with attempt fencing; separate API and
worker Deployments; `[Resumable]` tools.
