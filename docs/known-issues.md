# Known issues and open work

Difficulty is an estimate: **S** under a day, **M** one to three days, **L** a week or more.

## Code and operation

| # | Issue | Options | Difficulty |
|---|---|---|---|
| 1 | **A claimed task that never started is failed.** Under a saturated SQL Server a claim call can time out after it has committed; the task never runs and ends `failed` (it fails the LT-L2 criterion "no running task failed") | (a) Return such tasks to the queue, since they never ran (both providers, Execution and ControlPlane). (b) Keep failing them and word the criterion "no started task failed". (c) Start them where they were claimed | (a) M, (b) S, (c) M |
| 2 | **SQL Server: claims and heartbeats can stall at the start of a burst.** Once, no task started on any instance for 6 s and claims and heartbeats timed out; nothing was lost or fenced. A shorter stall reproduces (latch contention and log flushes of the first inserts into empty indexes); the 6 s do not | If it recurs, capture `sys.dm_exec_requests`, `sys.dm_os_waiting_tasks`, `sys.dm_os_wait_stats` and the error log during the stall | M to L |
| 3 | SQL Server: ending many tasks at once makes moves wait on each other (about 4.6 s for the longest of 6 000, against a 5 s limit) | Investigate the lock pattern; change the move statement or batch the endings | M |
| 4 | The per-owner queue cap can be exceeded by parallel calls | Count and insert in one statement on both databases; or document a soft limit | M / S |
| 5 | Retrying a call whose insert was reported failed can run the tool twice | Client-supplied idempotency keys (new feature) | L |
| 6 | Each accepted call reads the task back on a second connection | Return the stored times from the insert (storage and both providers) | M |
| 7 | The SDK logs every refused call as an error with a stack trace | Not possible with SDK 2.4.0; filter entries; report upstream | S |
| 8 | Packages carry no project or repository address | The release build passes it once the repository exists | S |
| 9 | The fast test subset takes about 9 minutes | Move the slowest tests out of it | S |
| 10 | Documents behind the code: `07-state-machine.md`, §6.7, §6.3, §4.1; no `Origin` or capability text in the architecture; Compose README gaps (Toxiproxy user agent, `down --profile`); SQL Server guide lacks `CREATE USER` | Edit; add a drift check | S |

## Compliance with the MCP Tasks extension

| Deviation | Strength | Options | Difficulty |
|---|---|---|---|
| D4: error `data` thrown by a tool is dropped by the SDK | Must | Capture it before the SDK; wait for an SDK fix | M, feasibility unknown |
| D6: `lastUpdatedAt` does not move on status, input or answers | Field meaning | Store and update a timestamp (schema change on both databases) | M |
| D7: a tool cannot ask for input before its task exists | Should | Keep as a design limit; supporting it means running tool code before queuing | L |
| Oversized JSON-RPC error and a result that cannot be stored end `failed` with a built error | Must | Treat the outcome-not-stored case as `completed` with an error result; shorten the error instead of replacing it | S to M |
| Authentication and token audience belong to the host | Must | See `samples/McpTasks.Sample.Authenticated` and [guides/authentication.md](guides/authentication.md) | - |

## Design limits

| Limit | Options | Difficulty |
|---|---|---|
| Clients without Tasks support can call no tool | Let selected tools run directly | M |
| Work lost to a crash or restart fails; it is not retried | Opt-in retry for tools that are safe to repeat | L |
| Tools see only the user's issuer and subject | Store chosen claims with the task, encrypted | M |
| A task with several questions resumes only when all are answered | Resume on each answer | M |
| A task waiting for input needs its instance to stay up | Resumable tools with checkpoints | L |
| An unreachable database at startup stops the host | Retry with backoff | S |
| One schema version per rolling deploy | Document; or support two | S / M |
| A deadlock between moves and the reaper on SQL Server returns an error once | Retry automatically | S to M |

Chosen behaviour, open to change: cancelled database calls are not interrupted in flight; SQL Server `migrate`
retries a refused connection for about 8 s (a wrong password fails later); a failed leader step ends the cleaner run;
leader callbacks run at most 16 at once; a result that cannot be stored is dropped after a bounded retry; browser
origins are refused until listed; a stored task is reported as accepted even if the read-back fails (7 s bound);
oversized results complete with an error result.

## Not built

The `dotnet new` template (the project is not packable; 1.0.0-preview.2 ships five packages); host notes and some
guides; tracing spans and the unreadable-request rule (CTL-027, TEL-010: Open); 18 of the 24 chaos and load
scenarios; the authenticated sample in Azure. Kubernetes is not supported (DD-11).

## Not verified

- The Azure system-scenario stage (`AZURE_STAGE2`) has not run; the Azure `fast` and `full` tiers and the release pipeline (rehearsal, publish and verification of the published packages) have run on a hosted runner. 1.0.0-preview.1 and 1.0.0-preview.2 are published to NuGet.
- The Service Bus broker has run on Azure (tier `broker` and the parity run, with Azure SQL); its leader-session take-over under failure is unmeasured (DD-14). PostgreSQL with the broker is tested only locally with the in-memory broker. The GitHub workflows do not run the `broker` tier (the release pipeline publishes the broker package).
- Residual broker risk: a crash or ended request between a cancel or answer write and its signal, with no repeat by the client, lets a cancelled tool run to its end or an answered wait reach its input timeout (DD-14).
- Microsoft Entra ID as the identity provider, including whether it accepts the MCP Inspector's login request.
- Azure SQL Managed Instance; PgBouncer; soak, envelope and cleaner catch-up tests; availability-group failover;
  stdio, stateful HTTP and older clients beyond the tests; a second schema version; Linux and macOS.
- On Azure: the queue-depth scaler on Azure SQL (off by default), CPU between requests, the manual Inspector tests.
- The Unix-only behaviours of the local `prestop` endpoint (replacing a stale socket file, keeping a file with
  content, no network port, account-only access, a relative socket path, the explicit endpoint option) have no test.

## Next steps before 1.0

Monitoring of the alert conditions of architecture §12, operations guides, a security review, then preview releases
with feedback. A faster system-test run on Azure (shorter termination grace, one restart for the two LT-L3 rows).
