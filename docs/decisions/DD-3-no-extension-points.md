# DD-3 · No extension points in v1

## Decision
v1 ships no `IMcpTaskSignalBus` and no public `IMcpTaskCache`. It keeps one internal, always-safe
optimisation: an in-memory cache of finished tasks, which never change and need no invalidation.

## Why
The instance loop polls every 500 ms whether or not a bus exists, so a signal bus would save no
database load; it would only cut cancel latency from ~0.5 s and pick-up from ~1 s. Caching running
status would need invalidation twice per change, a breaker, a shared-cache contract, a TTL guardrail
and test scenarios of its own. A running-task read is a primary-key lookup on a small table. The read problem that
matters — polling of a backlog — is solved more cheaply by server-chosen `pollInterval` and a rate
limit (§6.2).

## Consequences
There are no such interfaces, conformance suites, examples or chaos scenarios to maintain. Cancels
reach the owner within one poll (~0.6 s); queued work starts within ~1 s.

[DD-12](DD-12-optional-request-protection-and-owner-options.md) adds one public interface,
`IMcpTaskRequestProtector`. [DD-14](DD-14-signal-broker.md) adds the optional signal broker
`IMcpTaskSignalBroker`. The rest of this decision stands.

## Revisit when
`tasks/get` exceeds 30 % of database statements at measured peak (LT-L3), or a product needs cancel
or pick-up below 0.5 s. Both can be added in v1.x behind new interfaces without schema changes.
