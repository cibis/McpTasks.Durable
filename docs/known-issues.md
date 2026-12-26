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
| 8 | The fast test subset takes about 9 minutes | Move the slowest tests out of it | S |
| 9 | Documents behind the code: `07-state-machine.md`, §6.7, §6.3, §4.1; no `Origin` or capability text in the architecture; Compose README gaps (Toxiproxy user agent, `down --profile`); SQL Server guide lacks `CREATE USER` | Edit; add a drift check | S |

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

The `dotnet new` template (the project is not packable; 1.0.0 ships five packages); host notes and some
guides; the unreadable-request rule (CTL-027: Open); 18 of the 24 chaos and load
scenarios. Tracing spans exist (TEL-010 to TEL-017) and have run only in tests, not on Azure; the authenticated sample
has not run in Azure. Kubernetes is not supported (DD-11).

## Not verified

- The Azure system-scenario stage (`AZURE_STAGE2`) has not run; the Azure `fast` and `full` tiers and the release pipeline (rehearsal, publish and verification of the published packages) have run on a hosted runner. 1.0.0-preview.1 and 1.0.0-preview.2 are published to NuGet.
- The Service Bus broker has run on Azure (tier `broker` and the parity run, with Azure SQL); its leader-session take-over under failure is unmeasured (DD-14). PostgreSQL with the broker is tested only locally with the in-memory broker. The GitHub workflows do not run the `broker` tier (the release pipeline publishes the broker package).
- Broker mode measured on a local Service Bus emulator only: while the broker is unreachable no queued task starts until it answers again (the instances claim only after a wake-up they took, CTL-055), cancels and answers fail with a retryable error, and the first claim after the broker returns can take tens of seconds when a backlog built up. Polling mode is not affected. Broker latencies measured locally are lower bounds for Azure. Broker mode with 16 instances has not been run (the local emulator refuses more than about 10 connections; this is an emulator limit).
- A cancel or answer whose signal was never sent (a crash or ended request after the database write, with no repeat by the client) is found within about 35 s by the check of CTL-071 (DD-14); this check has run only in tests, not on Azure.
- Microsoft Entra ID as the identity provider: tokens of a real tenant (two test users, scope `mcp.access`, v2 tokens) were accepted by the authenticated sample, and a missing, malformed, tampered or other-audience token got 401. An interactive sign-in through the Microsoft sign-in page (authorization code with PKCE, redirect to `127.0.0.1`) gave a token the sample accepted, and with real tokens of two different users, neither could read, cancel or update the other's task. All of this ran locally on PostgreSQL. Not tested: tokens of another tenant, whether Entra accepts the MCP Inspector's login request, the consent screen, and the authenticated sample hosted on Azure (the environment scripts deploy the sample without authentication).
- Azure SQL Managed Instance; PgBouncer; soak, envelope and cleaner catch-up tests; availability-group failover;
  stdio, stateful HTTP and older clients beyond the tests; a second schema version; Linux and macOS.
- Broker mode against polling mode: the figures in the signal broker guide come from one run per figure (SQL Server on Azure with Service Bus; PostgreSQL and SQL Server locally with the emulator). Not measured: more than 20 instances, task rates above 50 per second, and the Service Bus cost. The statement counts of the database are read from its plan cache and are approximate, except for the task-read statement.
- On Azure: the queue-depth scaler is off by default. A scale rule with the same query added to a running app scaled 2 to 3 replicas within about 15 s of a burst and back to 2 about 7 minutes after it; the `enableQueueScaling` switch of the Bicep module itself and a run that needs the maximum replica count were not exercised. CPU between requests is not tested.
- Scale to zero on Azure (opt-in profile, SQL Server only): one Azure run in one region (Canada East). Measured there: the replica gone about 6 minutes after the last task ended, the database paused about 20 minutes after that, the first call from idle answered in 27 s. Not measured: a call that arrives while the replica is stopping, a task that waits for an answer across a scale-in, more than one replica (the profile allows one), other regions, and the real monthly cost (the figures in the guide are estimates from list prices). A task queued when its replica crashes while the app is at zero waits for the next request to wake the app.
- The Unix-only behaviours of the local `prestop` endpoint (replacing a stale socket file, keeping a file with
  content, no network port, account-only access, a relative socket path, the explicit endpoint option) have no test.

## Next steps before 1.0

Run the alert rules of architecture §12 on Azure (they are defined and checked only locally), operations guides, and
the Azure validation listed under "Not verified". A faster system-test run on Azure (shorter termination grace, one restart for the two LT-L3 rows).
