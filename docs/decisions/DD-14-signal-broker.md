# DD-14 · Optional signal broker replaces polling between instances

## Decision
`IMcpTaskSignalBroker` (public, Hosting) carries what instances tell each other:
- **work wake-ups:** a queue with competing receivers: each wake-up is received by one instance, which claims if it has a free slot. The sender limits them per tool to about 2 per second per instance (one at once, then one for every 500 ms or every 16 tasks), because an instance claims at most every 500 ms and takes at most 16 tasks per claim;
- **targeted signals:** cancelled, answered and ended, for one instance;
- **a leader channel:** instance registered and task queued, kept until the current leader takes them. The sender collects them for 500 ms and sends one message that lists up to 100 signals.

A broker registered in DI switches the instance to broker mode:
- broker mode replaces the polling of the instance loop; it adds only a slow check (see the rule below);
- the broker is optional with PostgreSQL and SQL Server;
- `McpTasks.Durable.AzureServiceBus` implements it on Service Bus Standard:
  - queue `work`;
  - session queue `signals`: one session per instance, plus the session `leader`.

The rule is database first, then publish, with no outbox:
- a failed cancel or answer signal returns a retryable error to the client;
- a cancel or answer signal that is never sent (the instance crashes, or the request ends, after the database write) is covered by a check every 30 s, while the instance has tasks of its own: the instance runs the poll statement once and acts on its result (CTL-071);
- a wake-up that waits in the sender's limiter is sent at the latest 500 ms later; a lost one is covered by the leader's wake-up checks, which find it 30 to 40 s after the task was queued;
- a lost leader message is covered by the leader's safety scan (DD-15).

## Why
Polling between instances is the main idle database load: claim and poll every 500 ms on every
instance. A broker moves that
traffic to a system built for it, and cuts cancel and pick-up latency.

## Consequences
- **Message volume.** Without the two limits the broker sent about two messages per task (a wake-up and a leader message), which is more than a Service Bus emulator handles at 50 tasks per second; with them the volume is about 4 messages per second per instance, whatever the task rate. The leader learns about a task up to 500 ms late, which does not matter because expiry is minutes away. Instances are upgraded together: an instance with the older version cannot read the merged leader message.
- **Residual risk, bounded.** If the instance crashes, or the client's request ends, between a cancel or
  answer write and its signal, and the client does not repeat the call:
  - the instance that runs the task notices within about 35 s, by the check of CTL-071 (30 s interval, plus
    a wait of at most 5 s); until then a cancelled tool keeps running and an answered wait does not resume;
- **One more public interface and package.** The interface is in the core; the Service Bus package
  depends on Azure.Messaging.ServiceBus.
- **Tests:**
  - locally, with an in-memory broker with fault injection, on SQL Server and PostgreSQL;
  - on Azure, the `broker` tier on Azure SQL;
  - PostgreSQL with the broker is not run on Azure.

This revises DD-3's "no signal bus".

## Revisit when
The check of CTL-071 proves too slow or too costly in practice, which would ask for an outbox. Or another bus is requested;
it implements the same interface.
