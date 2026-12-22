# DD-15 · Idle load: scheduled leader, statistics on demand, polling back-off

## Decision
- **Scheduled leader (broker mode).** The leader keeps timers in memory instead of a 5 s cycle:
  - a lease check per instance at its lease expiry;
  - a deadline per unfinished task at `expiresAt`;
  - a wake-up check every 10 s: one read of the tools that have a task queued for 30 s or more, one wake-up per tool;
  - the cleaner at the earliest `delete_after`, at least every 10 min (SQL only);
  - a safety scan every 30 min.

  It learns about new instances and tasks on the broker's leader channel. A new leader rebuilds its
  timers from a full read. Instances detect a leader change with a timer at the leader's lease expiry.
- **Admission statistics on demand (broker mode).** They are computed when an enqueue or a claim
  needs them, and cached for 5 s.
- **Idle back-off (polling mode).** An instance that owns no task and found nothing backs off its
  instance loop from 500 ms to 5 s. A found task, an owned task or a local enqueue resets it.

## Why
An idle deployment should not query the database every few hundred milliseconds. In broker mode, the
only remaining idle accesses are heartbeats (one per instance every 5 s), the database health sampling (three statements per instance every 30 s) and one lease read per instance per lease period.

## Consequences
- **Leader memory.** The leader holds one timer per unfinished task, about 100 bytes each.
- **Lost leader message.** A lost leader message delays a task's deadline until the next safety scan.
  Every leader action is a conditional write, so duplicates, stale timers and two leaders at once are
  harmless.
- **Back-off latency.** Polling mode with back-off starts the first task after a quiet period up to 5 s
  later.
- **Heartbeats stay.** They are the self-fence and the dead-instance detection.

## Revisit when
Idle heartbeat cost matters. The next step is a lease on demand: an idle instance releases its lease
and stops heartbeating, with leader election through the broker. It needs its own decision record and
the chaos and load matrix.
