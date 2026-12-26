# 11 Packaging and deployment

Five NuGet packages in 1.0.0-preview.2 (the template follows in a later preview) and two tested reference deployments. **Anything that affects correctness lives
in the library and cannot be switched off; anything that depends on the environment lives in
reference material that users copy and adapt.**

## 11.1 What ships where

| Item | Where | Contents |
|---|---|---|
| `McpTasks.Durable` | nuget.org | Store, pipeline, admission, queue and claim, lifecycle loops, health checks, telemetry. No database driver. |
| `McpTasks.Durable.PostgreSql` | nuget.org | PostgreSQL dialect, schema scripts, migration bundle; depends on Npgsql. `o.UsePostgreSql(…)`. |
| `McpTasks.Durable.SqlServer` | nuget.org | SQL Server dialect, schema scripts, migration bundle; depends on Microsoft.Data.SqlClient. `o.UseSqlServer(…)`. |
| `McpTasks.Durable.AzureServiceBus` | nuget.org | Signal broker on Azure Service Bus (DD-14); depends on Azure.Messaging.ServiceBus. `services.AddMcpTasksAzureServiceBus(…)`. The broker interface itself is in the core. |
| `McpTasks.Conformance` | nuget.org | xUnit suite with Testcontainers for any `IMcpTaskStore`; cross-instance tests; fixtures for both databases. |
| `McpTasks.Templates` | nuget.org | `dotnet new mcp-tasks-server`. Not in 1.0.0-preview.2 (template content not written, REF-001). |
| Sample server, Compose | GitHub | Copy and adapt; Compose has a PostgreSQL and a SQL Server profile; chaos and load tests run against both locally. The GitHub Actions workflows `pr` and `azure` (tiers fast and full) have run; the release workflow has not published yet. |
| Cloud and host notes | GitHub docs only | Azure Container Apps, systemd, Windows Service. Azure is the only cloud in the plans. Container Apps with Azure SQL and a Key Vault wrapped key ring is exercised by the Azure scripts (`deploy/azure/`), run by hand and by the GitHub `azure` workflow (tiers fast and full). Kubernetes is not supported (DD-11). |

**Schema has one delivery path** (the bundle is the server's `migrate` command, DD-10): versioned, idempotent SQL scripts, packaged as a migration bundle
that a migrate job runs before the apps start. There is no schema renaming, no table prefix, no
placing of the model in the user's `DbContext` and no automatic schema creation outside Development.
**IIS is
not supported** (app-pool recycles are unscheduled restarts, DD-1); run Kestrel as a Windows Service.

## 11.2 What users can change

| Extension point | What it allows |
|---|---|
| Options | Provider and connection string; the timers and limits in §10 (all bind from configuration, e.g. `Tasks__LeaseSeconds`). |
| Signal broker | Register one `IMcpTaskSignalBroker` (for example `AddMcpTasksAzureServiceBus`) to switch from polling between instances to broker mode (DD-14). Optional with both providers. |
| Owner resolution | Replace the default issuer-plus-subject rule, e.g. to scope tasks by tenant. The default refuses a request without issuer or subject (HST-038). |
| Terminal-task callback | User code after a move commits, for audit, billing or export. Best effort; cannot change the outcome. |
| Instance labels | Replica, host, region on the instance row and telemetry. |

```csharp
builder.Services.AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<ReportTools>()
    .WithDurableTasks(o =>
    {
        o.UsePostgreSql(builder.Configuration.GetConnectionString("Tasks")!);
        o.MaxConcurrentTasks = 50;
    });
// API names are illustrative.
```

## 11.3 Running on a platform

| Probe | Checks | Must not check |
|---|---|---|
| `/health/live` | Process responsive; heartbeat thread ticked recently, whether or not the database answered. | The database: an outage must never restart instances. |
| `/health/ready` | Database reachable recently; instance active; not fenced; not draining. | Capacity: admission handles load. |
| `/health/startup` | Schema at the expected version or newer; own instance row inserted. | — |

The library registers the checks; the host maps the three endpoints (HST-024).

### Rollout and scale-in rule (L5)

Replace instances one at a time, starting the new one before the old one stops. The grace or stop timeout
(default 330 s, about p95 task duration + 30 s) must cover the drain window, and `prestop` (unready, stop
claiming, short wait) runs before the stop signal where the platform allows it.

If p95 task duration including input waits is shorter than the drain window, scale in automatically: the
removed instance's tasks finish during the drain, so scale-in adds nothing to E. Otherwise scale out
automatically but do not scale in automatically; scale in during a quiet window, one instance at a time.
Each such scale-in counts toward R in the DD-1 budget.

### Settings that matter

| Setting | Typical value |
|---|---|
| Grace or stop timeout | 330 s |
| Data Protection key ring (only with `UseDataProtection()`, DD-12) | in the database, shared by every instance |
| `Tasks:LeaseSeconds` / `Tasks:SelfFenceAfterSeconds` | 90 / 75 |
| `Tasks:MaxConcurrentTasks` / `Tasks:MaxWaitingTasks` | 50 / 200 |
| `Tasks:MaxQueuedPerOwner` / `Tasks:MaxQueuedTasks` | 100 / 10 000 |
| Longest input wait | 60 min |
| Main pool | 20, plus 3 control connections per instance (§9.4) |

**Must keep on every platform:** a liveness probe without the database; a grace or stop timeout of
at least the drain window; one shared key for request protection when it is used (with the Data Protection
protector, one shared key ring: any instance may decrypt a queued request; DD-12); CPU that stays allocated outside requests, because tools run after the
HTTP response. Scaling to zero is allowed only while nothing runs, waits or is queued: the sample server's
opt-in scale-to-zero profile reports that with a busy marker (REF-046 to REF-051; `deploy/azure/SETUP.md`
section 27).

## 11.4 Startup guardrails

- Self-fence threshold must be at most lease − 3 heartbeats; the lease must be at least 6 heartbeats.
- `WithTasks` and `WithDurableTasks` cannot both be registered.
- With `UseDataProtection()` (DD-12), outside Development, a Data Protection key ring in the default per-machine
  store **stops startup**. Without request protection there is no key ring to check; the server logs one warning
  that requests are stored unencrypted. The samples keep the key ring in the task database, on either provider.
- A missing or older schema version stops startup and names the `migrate` command (DD-10); a newer
  one passes, so old instances can restart during a rolling deploy (HST-022).
- SQL Server: RCSI off stops startup; `finished_tasks` with an FK, trigger or CHECK constraint stops
  startup (the move relies on `OUTPUT … INTO`); ADR off logs a warning.
- `FinishedRetention` below the task TTL is refused.
- A host shutdown timeout shorter than the drain window plus the safety margin logs a warning.
