# Azure Service Bus signal broker (`servicebus`)

Implements the public `IMcpTaskSignalBroker` (Hosting) on Azure Service Bus: work wake-ups on the
queue `work` (receive and delete) and signals for one instance on the session-enabled queue
`signals` (session id = instance id), and the leader channel on the fixed session `leader` of
`signals` (the session lock holder is the one receiver). A registered broker switches the instance
to broker mode. Tested on Azure only; the tests belong to other modules.

## Read for a task
- Spec: `docs/specs/servicebus.md` (SBR-*), plus HST-045, HST-046, HST-049, HST-050 in `docs/specs/hosting.md`.
- The contract to implement: `IMcpTaskSignalBroker` and its records in
  `src/McpTasks.Durable/Hosting/Contracts/` (XML docs) and that folder's `README.md`.
- Design: `docs/decisions/DD-14-signal-broker.md` (broker, broker mode), `DD-15-idle-load.md` (leader
  safety scan). The broker is optional with PostgreSQL and SQL Server.

## Contracts
- **Owns:** the public `AddMcpTasksAzureServiceBus` extensions and `AzureServiceBusBrokerOptions`
  (`PublicAPI.*.txt`).
- **Uses:** Hosting contracts (`IMcpTaskSignalBroker`, `McpTaskWork`, `McpTaskSignal`,
  `McpTaskSignalKind`, `DurableTasksOptions.LeaseSeconds` for the signal TTL).
- **Consumed by:** cloud (Bicep must create the entities of SBR-008), control-plane (via the interface).

## Must never break
- Ids, kinds and tool names only in messages, never payloads (SBR-006).
- No entity is created at run time; a missing entity is a clear `InvalidOperationException` (SBR-007).
- A signal is completed only after the handler returns; a failed handler abandons it (SBR-005).
- Work is received with no prefetch: an instance takes a wake-up only when it asks (SBR-003).
- Leader signals live 10 min; the `signals` queue TTL must not be shorter (SBR-008, SBR-010). The leader
  session is held while idle (no idle release) so only the holder receives (SBR-011).
- Wake-ups are limited per tool (500 ms, 16 followers per send; `WakeUpLimiter`) and leader signals are
  collected for 500 ms into one message (`LeaderMessageCollector`); both flush on dispose before the senders
  close, and never send under their lock (SBR-013 to SBR-016).
- The leader message format (`mcptasks.signals`) is read together with the old single-signal format; an old
  receiver cannot read the new one, so instances are upgraded together (SBR-017). Leader handlers may run
  twice for a signal (abandoned message): they must be idempotent.

## Layout
Root only: `AzureServiceBusServiceCollectionExtensions` (registration), `AzureServiceBusBrokerOptions`,
`AzureServiceBusSignalBroker`, `SignalSubscription` (instance session processor), `LeaderSubscription`
(leader session: lock, renew, retry), `SignalMessages` (format), `WakeUpLimiter`, `LeaderMessageCollector` (time logic, `TimeProvider`), `Log`.
