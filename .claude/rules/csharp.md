---
paths:
  - "src/**/*.cs"
  - "tests/**/*.cs"
  - "samples/**/*.cs"
---

# C# conventions

- Namespace = assembly root + folder path (`McpTasks.Durable.Storage.Contracts`).
  File-scoped namespaces. One public or contract type per file, file named after it.
- `internal` by default. Only `Hosting/Contracts/` declares `public` types (HST-003).
- A module's implementation references other modules only through their `Contracts/` namespace.
- Async all the way; every async method takes a `CancellationToken`. Library code uses
  `ConfigureAwait(false)`.
- Time: inject `TimeProvider`. Monotonic durations use `TimeProvider.GetTimestamp()`. Never compare
  local wall-clock time with database time; leases and TTLs use the database clock (STO-016).
- Control-plane loops run on dedicated threads (`CTL-001`), not `Task.Run` on the thread pool.
- No static mutable state. No service locator. Options via `IOptions<DurableTasksOptions>`.
- Log with `LoggerMessage` source-generated methods; event names match the metric names where one
  exists.
- XML doc comments on every contract member, citing the requirement ID (`<remarks>STO-011</remarks>`).
