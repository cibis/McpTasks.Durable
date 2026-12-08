# 15 Assumptions and open questions

Each item names the module whose spec changes when it is settled.

| # | Topic | Assumption / question | Affects |
|---|---|---|---|
| Q1 | Deploy frequency | DD-1 assumes ~one fleet-equivalent restart a week or fewer. Confirm with operating teams; measure from day one. | ControlPlane, Telemetry |
| Q2 | SQL Server editions and hosting | SQL Server 2019+, Azure SQL Database or Managed Instance. Confirm minimum version, whether RCSI can be enabled on target databases, each Azure SQL tier's worker/session limits. An S1 database refuses requests beyond 90 concurrent ones; `migrate`, the schema and the guardrails work on Azure SQL Database. | sqlserver |
| Q3 | SDK internals | **Settled.** Task support is in the separate package `ModelContextProtocol.Extensions.Tasks` 2.4.0 (an earlier check of the core packages missed it). Design and proof: DD-9. Open: behaviour under later SDK versions. | Protocol, Hosting |
| Q4 | Spec details (SEP-2663) | **Settled against the 2026-07-28 tasks specification.** A queued task is `working`; `tasks/cancel` and `tasks/update` return an empty acknowledgement and SHOULD error for an unknown task; a second answer to an answered request is ignored; a tool result with `isError` is `completed`, and `failed` carries a JSON-RPC `error`; a task is returned only to a client declaring the extension (`-32021`); `createdAt`, `lastUpdatedAt`, `ttlMs` are required. The specification says nothing on retry-after data for refusals. | Protocol, Conformance |
| Q5 | Drain-rate estimate | A 15-minute window may lag sharp bursts. LT-L6 decides whether a shorter window or a duration-based estimate is needed. | Protocol, ControlPlane |
| Q6 | Stored identity | Which identity claims each tool needs to run on another instance, and how long they stay valid while queued, per tool. `AdmissionMaxWait` must not exceed that validity. Today a replayed tool sees only the owner's `iss` and `sub` (PRO-051), so role or scope checks fail on replay. | Protocol, Hosting |
| Q7 | Failover times | Vary by provider, tier and configuration. The 90 s lease assumes failovers under 70 s; teams measure theirs. | Hosting (defaults), reference |
| Q8 | Off-peak scale-in | Closed: Kubernetes is not supported (DD-11), so there is no scheduled scale-in job. | reference |
| Q9 | GitHub repository visibility and NuGet naming | Make reference material public or publish as a release archive; apply for the `McpTasks.` prefix reservation on nuget.org after the first release (optional; the first release does not wait for it). | repo |
