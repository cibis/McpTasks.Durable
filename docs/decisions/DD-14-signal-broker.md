# DD-14 · Optional signal broker replaces polling between instances

## Decision
`IMcpTaskSignalBroker` (public, Hosting) carries what instances tell each other:
- **work wake-ups:** topic style, received by one instance with a free slot;
- **targeted signals:** cancelled, answered and ended, for one instance;
- **a leader channel:** instance registered and task queued, kept until the current leader takes them.

A broker registered in DI switches the instance to broker mode:
- broker mode replaces the polling of the instance loop; it does not add to it;
- the broker is optional with PostgreSQL and SQL Server;
- `McpTasks.Durable.AzureServiceBus` implements it on Service Bus Standard:
  - queue `work`;
  - session queue `signals`: one session per instance, plus the session `leader`.

The rule is database first, then publish, with no outbox:
- a failed cancel or answer signal returns a retryable error to the client;
- a lost wake-up is covered by the leader's wake-up checks;
- a lost leader message is covered by the leader's safety scan (DD-15).

## Why
Polling between instances is the main idle database load: claim and poll every 500 ms on every
instance. A broker moves that
traffic to a system built for it, and cuts cancel and pick-up latency.

## Consequences
- **Residual risk.** If the instance crashes, or the client's request ends, between a cancel or answer
  write and its signal, and the client does not repeat the call:
  - a cancelled tool runs to its end, and its result is discarded;
  - an answered wait ends at the input timeout.
- **One more public interface and package.** The interface is in the core; the Service Bus package
  depends on Azure.Messaging.ServiceBus.
- **Tests:**
  - locally, with an in-memory broker with fault injection, on SQL Server and PostgreSQL;
  - on Azure, the `broker` tier on Azure SQL;
  - PostgreSQL with the broker is not run on Azure.

This revises DD-3's "no signal bus".

## Revisit when
The residual risk shows up in practice, which would ask for an outbox. Or another bus is requested;
it implements the same interface.
