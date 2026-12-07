# 6 Execution model and core flows

A tool call is admitted, stored as a queued task and answered at once; instances with free capacity
claim it. Load follows free capacity, new instances help straight away, and a full fleet refuses
new calls early instead of accepting work that would expire in the queue.

| File | Flow | Owning module |
|---|---|---|
| [6.1-admission.md](6.1-admission.md) | Admission checks, refusal errors, `retryAfterSeconds` | Protocol (statistics: ControlPlane) |
| [6.2-creation-and-polling.md](6.2-creation-and-polling.md) | Enqueue, `CreateTaskResult`, `pollInterval`, rate limit | Protocol |
| [6.3-instance-loop.md](6.3-instance-loop.md) | Poll own rows, reconcile registry, claim | ControlPlane |
| [6.4-input-and-answers.md](6.4-input-and-answers.md) | Held waits, answer write, delivery claim, slot gating | Protocol (write) · Execution (delivery) |
| [6.5-cancel.md](6.5-cancel.md) | Cross-instance cancel | Protocol · ControlPlane |
| [6.6-heartbeat-fence-reaper.md](6.6-heartbeat-fence-reaper.md) | Heartbeat, watchdog, leader, reaper | ControlPlane |
| [6.7-ending-and-results.md](6.7-ending-and-results.md) | Status-message coalescing, final move retry | Execution |
| [6.8-graceful-shutdown.md](6.8-graceful-shutdown.md) | preStop, drain deadline, mark drained | ControlPlane (probes: Hosting) |
