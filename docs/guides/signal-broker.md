# Signal broker (Azure Service Bus)

How to replace the polling between instances with Azure Service Bus, using
`McpTasks.Durable.AzureServiceBus`. The requirements are in `docs/specs/servicebus.md` (SBR) and the
hosting spec (HST-045, HST-046).

## What it changes

Without a broker each instance polls the database for queued work, for cancellations of the tasks it
runs and for answers to their input requests. With a broker:

- a new task sends a wake-up to the queue `work`; an instance with a free slot takes it and claims the
  oldest queued tasks, so the order stays first in, first out (CTL-054);
- an instance that receives a wake-up claims at once if its last claim started at least 500 ms earlier;
  otherwise it claims when 500 ms have passed since the start of its last claim, and that claim takes
  everything queued (up to 16 tasks or its free slots);
- so under steady load a claim collects several tasks, and the first task after a quiet time is claimed
  at once;
- a follow-up claim at once happens only when the last claim was full (it returned as many tasks as it
  asked for); a claim that returned fewer ends the chain;
- a claim and its follow-ups use one database connection;
- wake-ups are limited per tool (SBR-013, SBR-014): the first task after a quiet time sends one at once;
  after that an instance sends at most one wake-up per 500 ms and one for every 16 announced tasks.
  Tasks that arrive in between are covered by the next wake-up, which a claim answers with up to 16
  tasks. The limit needs no database read and no coordination between instances. So the wake-up
  volume of an instance stays at about 2 messages per second per tool however many tasks arrive, and
  at a slow task rate each task still sends its own wake-up;
- a cancellation or an answer for a task that runs on another instance is sent to that instance only,
  on the session-enabled queue `signals` (session id = instance id);
- the leader is scheduled instead of running a 5 s cycle (DD-15, CTL-059 to CTL-066): it keeps in
  memory a lease check per instance at its lease end, a deadline per unfinished task at `expiresAt`,
  a wake-up check every 10 s, and a safety scan; it learns about new instances and tasks on the
  broker's leader channel;
- the messages to the leader are collected for 500 ms and sent as one message that lists up to 100
  signals (SBR-015, SBR-017); an instance therefore sends about 2 leader messages per second however
  many tasks arrive. The leader learns of a task up to 500 ms late, which does not matter because it
  needs deadlines only;
- the wake-up check (CTL-063) reads which tools have a task queued for 30 s or more and announces one
  wake-up per tool; a task that stays queued is announced again at each check, so a lost wake-up is
  found 30 to 40 s after the task was queued;
- admission statistics are read when an enqueue or a claim needs them, and kept for 5 s (CTL-068).

The database stays the source of truth: every change is written there first, then announced. A lost
message delays work; it does not lose it.

### When broker mode is worth it

The figures below were measured with 4 instances, PostgreSQL 17 and the Azure Service Bus emulator on
one machine. Broker latencies come from the emulator. Database figures
do not depend on latency.

Azure figures, one measured run each, on SQL Server (Azure SQL S2) with Azure Service Bus. Statement counts
come from the database plan cache and are approximate, except the task-read statement. Other loads and
instance counts are not measured.

| Topic | Polling mode | Broker mode |
|---|---|---|
| Idle, 2 instances (statements/s) | 3.9 | 0.7 |
| Idle, 4 instances (statements/s) | 6.4 | 1.4 |
| Idle, 8 instances (statements/s) | 10.0 | 2.5 |
| Idle growth per added instance (statements/s) | about 0.9 | about 0.3 |
| Cancel reaches another instance (median) | 296 ms | 45 ms |
| Answer completes (median) | 400 ms | 83 ms |

The cancel and answer rows used 4 instances and 2 tasks per second.

| Topic | Polling mode | Broker mode | Difference |
|---|---|---|---|
| Cancel reaches another instance (median) | 247 to 303 ms | 23 to 41 ms | about 240 ms faster at every rate tested |
| Answer reaches another instance (median) | 269 to 329 ms | 33 to 75 ms | about 240 ms faster, unless all slots are full |
| Idle database load | 8.86 statements/s | 1.11 statements/s | 87 % lower |
| Statements per task at 0.5 tasks/s | 56.1 | 19.0 | 66 % lower |
| Statements per task at 2 tasks/s | 26.8 | 15.6 | 42 % lower |
| Statements per task at 5 tasks/s | 18.2 | 14.6 | 20 % lower |
| Statements per task at 10 tasks/s | 14.5 | 13.3 | 8 % lower |
| Statements per task at 25 to 50 tasks/s | 12.1 and 11.2 | 11.7 and 11.1 | 3 % and 1.5 % lower |
| Task pick-up at 25 and 50 tasks/s (median) | | | 11 ms and 25 ms slower in broker mode |
| Throughput and queue wait with all slots full | | | no difference |

- The database saving per task is largest at low rates and almost gone at 10 to 50 tasks/s.
- An answer needs a free slot, so with all slots full its latency is the same in both modes.
- Broker mode does not start more tasks per second and does not shorten the wait in a full queue.

Conclusions, each measured on one setup (SQL Server on Azure with Service Bus, or local PostgreSQL and
SQL Server with the emulator):

1. Idle database load is about 75 to 80 % lower in broker mode. It grows by about 0.3 statements/s per
   added instance, against about 0.9 in polling mode (Azure).
2. A cancel or an answer that reaches another instance is several times faster in broker mode: median
   about 45 ms against about 296 ms for a cancel, about 83 ms against about 400 ms for an answer (Azure).
3. Under a sustained load with many instances and long tasks, broker mode used about 37 % fewer database
   statements in total than polling mode, and about 54 % fewer without the client's task reads (SQL
   Server on Azure with Service Bus, 20 instances, one run).
4. At high task rates (25 tasks/s and more) the statements per task and the pick-up time are about the
   same in both modes, so the benefit is small there (local).
5. The statements of the client's `tasks/get` reads cost the same in both modes.
6. Both database engines behave the same in both modes.
7. The Service Bus cost was not measured.

Polling mode is simpler. Choose broker mode for a low database load when idle, at low task rates and
under a sustained load with many instances, and when a fast cancel or answer matters. Broker mode also depends on Service Bus: see the next section.

### Message volume

An instance sends at most about one wake-up per 500 ms per tool and one merged leader message per
500 ms window. About 2 messages per second per tool and about 2 leader messages per second is the limit
however fast tasks arrive, so the message cost does not grow with the task rate. Cancels and answers
add one message each.

### Broker mode and polling mode

| | Polling mode (no broker) | Broker mode |
|---|---|---|
| Work, cancellations, answers | each instance polls the database every 500 ms; an idle instance backs off up to 5 s (CTL-069) | messages on `work` and `signals` |
| Leader | a 5 s cycle of reaper and cleaner | timers per instance and per task deadline, a wake-up check every 10 s, plus a safety scan |
| Admission statistics | refreshed every 5 s | on demand, kept for 5 s |
| Idle database access | one poll statement per loop tick, every 500 ms; an idle instance doubles the interval up to 5 s (CTL-020, CTL-069); heartbeats continue | heartbeats and one lease read per instance per lease period; an instance with tasks of its own also runs one poll statement every 30 s (CTL-071) |

In polling mode the back-off means the first task after a quiet period can start up to 5 s later; a
task enqueued on the same instance resets it at once.

### Sizing the namespace

Per instance the broker sends about 2 wake-ups per second per tool and about 2 leader messages per
second, plus the targeted cancellation and answer messages, which follow user actions. The message
rate is bounded by these limits, not by the task rate, so it does not grow when tasks arrive faster.
Size the namespace for the number of instances times these rates; a Standard namespace has no
practical limit at them.

### Upgrading

Upgrade all instances of one deployment together to this version. The format of the leader message
changed, and an older receiver cannot read the new one. An instance of an older version cannot read the merged leader message:
it logs it as not written by the broker and completes it, so the signals in it are lost to that
instance. If it is the leader, they are covered only by the leader's 10 s wake-up check and the
30 minute safety scan. Newer instances read the messages of older ones.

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
`work` (sessions off) and the queue `signals` (sessions on), with these settings (SBR-008):

| Setting | `work` | `signals` |
|---|---|---|
| Sessions | off | on (`requiresSession: true`); carries the instance sessions and the leader session `leader` |
| Lock duration | 30 s | 30 s |
| Default message time to live | at least 10 min (for example 10 min) | at least 10 min; at least the 10 min of the leader messages (for example 15 min): Service Bus keeps the shorter of message and queue time to live, so a shorter queue value cuts leader signals short |
| Max delivery count | 10 | 10 |
| Dead-lettering on expiration | off | off |
| Duplicate detection | off | off |
| Partitioning | not required | not required |

The application's identity needs `Azure Service Bus Data Sender` and `Azure Service Bus Data Receiver`
on the namespace or on both queues. It needs no Manage right.

## When Service Bus is unreachable

This section is what broker mode costs. Polling mode is not affected by a Service Bus outage.

- While the broker cannot be reached, no queued task starts: an instance claims only after a wake-up
  it took. In a 60 s outage at 0.5 tasks/s none of the tasks queued during it started. At 10 tasks/s
  22 of about 565 started, and the backlog needed tens of seconds more to drain after the broker
  returned.
- An instance whose broker calls have failed for 30 s claims only after a wake-up it took and reports
  not ready until the broker answers again (CTL-055). Running tools continue.
- The first claim happens as soon as the broker answers again (CTL-054).
- Instances recover on their own; they need not be replaced.
- To watch for this, alert on readiness, and on `mcptasks.queue.depth` and `mcptasks.queue.oldest_age`
  (see `monitoring.md`). Use these two gauges as the autoscaling input. Do not use the Service Bus
  queue length, because the wake-up limit keeps it short.
- Standard Service Bus has a 99.9 % availability SLA, about 43 minutes a month.
- A cancel or an answer whose message cannot be sent ends the call with a retryable error (code
  `-32603`, `data.reason` `signal_failed`, `data.retryAfterSeconds` 5). What the call wrote stays written:
  the cancel is stored, and the tool stops when the instance running it learns of it, at the latest
  within the 30 s check below, even if the call is not repeated. Repeating the call is harmless and tells
  the instance at once.
- Creating a task still succeeds, but its wake-up and the message to the leader may be lost. Each
  instance whose broker answers again claims once at once (CTL-054), so a task queued during the outage
  is picked up then. A task still unclaimed is announced again by the leader's wake-up check, which runs every 10 s and
  announces tasks queued for 30 s or more, and by its safety scan, which runs every 30 minutes
  (SBR-010).
- An outage longer than `Tasks:MaxInputWait` fails waiting tasks with `input_timeout`.
- The database write and the send are not one transaction. A signal that is lost (for example when an
  instance crashes between the two) is caught by the check of CTL-071: the instance that runs a task
  polls the database at least every 30 s and acts on the result, so a cancelled tool is cancelled and an
  answered wait resumes within about 35 s. Repeating the call still makes it immediate.

## The samples

The sample server and the authenticated sample turn the broker on with `ServiceBus__Namespace`
(`<namespace>.servicebus.windows.net`); unset or blank means no broker (REF-040), with either
provider. Their `migrate` and `prestop` do not use it. They sign in with
`DefaultAzureCredential`, with `Sample__ManagedIdentityClientId` as the user-assigned identity when
set, and use the queue names `work` and `signals` unless `ServiceBus__WorkQueueName` and
`ServiceBus__SignalQueueName` say otherwise (blank keeps the default). A test host that registers its
own `IMcpTaskSignalBroker` leaves `ServiceBus__Namespace` unset (one broker only, HST-046).
