# Signal broker (Azure Service Bus)

How to replace the polling between instances with Azure Service Bus, using
`McpTasks.Durable.AzureServiceBus`. The requirements are in `docs/specs/servicebus.md` (SBR) and the
hosting spec (HST-045, HST-046).

## What it changes

Without a broker each instance polls the database for queued work, for cancellations of the tasks it
runs and for answers to their input requests. With a broker:

- a new task sends a wake-up to the queue `work`; an instance with a free slot takes it and claims the
  oldest queued tasks as usual, so the order stays first in, first out;
- a cancellation or an answer for a task that runs on another instance is sent to that instance only,
  on the session-enabled queue `signals` (session id = instance id);
- the leader is scheduled instead of running a 5 s cycle (DD-15, CTL-059 to CTL-066): it keeps in
  memory a lease check per instance at its lease end, a deadline per unfinished task at `expiresAt`,
  a wake-up check per queued task every 30 s, and a safety scan; it learns about new instances and
  tasks on the broker's leader channel;
- admission statistics are read when an enqueue or a claim needs them, and kept for 5 s (CTL-068).

The database stays the source of truth: every change is written there first, then announced. A lost
message delays work; it does not lose it.

### Broker mode and polling mode

| | Polling mode (no broker) | Broker mode |
|---|---|---|
| Work, cancellations, answers | each instance polls the database every 500 ms; an idle instance backs off up to 5 s (CTL-069) | messages on `work` and `signals` |
| Leader | a 5 s cycle of reaper and cleaner | timers per instance and per task, plus a safety scan |
| Admission statistics | refreshed every 5 s | on demand, kept for 5 s |
| Idle database access | the instance loop, backed off | heartbeats and one lease read per instance per lease period |

In polling mode the back-off means the first task after a quiet period can start up to 5 s later; a
task enqueued on the same instance resets it at once.

## Which stores

| Store | Broker |
|---|---|
| SQL Server and Azure SQL | optional; broker mode tested locally with an in-memory broker, and with Service Bus in Azure on Azure SQL |
| PostgreSQL | optional; broker mode tested locally only, with an in-memory broker; never in Azure |

The Service Bus broker itself is tested only in Azure; locally, broker mode runs against an in-memory
broker with fault injection (DD-14).

## Register

```csharp
using Azure.Identity;
using McpTasks.Durable.AzureServiceBus;

builder.Services.AddMcpTasksAzureServiceBus(
    "<namespace>.servicebus.windows.net", new DefaultAzureCredential());
```

A registered broker switches the instance to broker mode; without one it polls. A connection-string
overload exists for a shared access key, and an overload with a `configure` action changes the queue
names. The registration never connects.

## Infrastructure

The broker creates no entity. The deployment creates, on a Standard (or Premium) namespace, the queue
`work` (sessions off) and the queue `signals` (sessions on), with the settings of SBR-008. The
application's identity needs `Azure Service Bus Data Sender` and `Azure Service Bus Data Receiver`.

## When Service Bus is unreachable

- An instance whose broker calls have failed for 30 s claims only after a wake-up it took and reports
  not ready until the broker answers again (CTL-055). Running tools continue.
- A cancel or an answer whose message cannot be sent returns a retryable error; repeating the call is
  harmless. Creating a task still succeeds; the leader's re-send announces it later.
- An outage longer than `Tasks:MaxInputWait` fails waiting tasks with `input_timeout`.
- If an instance crashes between the database write and the send, and the client does not repeat the
  call, a cancelled tool runs to its end (its result is discarded) or an answered wait ends at the
  input timeout.

## The samples

The sample server and the authenticated sample turn the broker on with `ServiceBus__Namespace`
(`<namespace>.servicebus.windows.net`); unset or blank means no broker (REF-040), with either
provider. Their `migrate` and `prestop` do not use it. They sign in with
`DefaultAzureCredential`, with `Sample__ManagedIdentityClientId` as the user-assigned identity when
set, and use the queue names `work` and `signals` unless `ServiceBus__WorkQueueName` and
`ServiceBus__SignalQueueName` say otherwise (blank keeps the default). A test host that registers its
own `IMcpTaskSignalBroker` leaves `ServiceBus__Namespace` unset (one broker only, HST-046).
