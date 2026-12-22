# Internal units of the Service Bus broker (for unit tests)

Not a public contract: these `internal` types are visible to `McpTasks.Durable.AzureServiceBus.Tests`
(`InternalsVisibleTo` in the csproj). All are in the namespace `McpTasks.Durable.AzureServiceBus`.
Behaviour: `docs/specs/servicebus.md` SBR-013 to SBR-017. Hosting types (`McpTaskSignal`,
`McpTaskSignalKind`) are in `McpTasks.Durable.Hosting.Contracts`; `McpTaskSignal(Kind, TaskId, RequestId = null,
ToolName = null, ExpiresAt = null)` is a public record.

## TimeProvider members used

A fake must support: `GetTimestamp()` and `TimestampFrequency` (the non-virtual `GetElapsedTime(start, end)` is
built on them), `CreateTimer(callback, state, dueTime, period)` (a one-shot timer: the period is
`Timeout.InfiniteTimeSpan`; the timer is disposed when it fires and on dispose), and, through
`Task.WaitAsync(TimeSpan, TimeProvider)` in dispose, `CreateTimer` again. `GetUtcNow` and `GetLocalNow` are not
used. Timer callbacks run synchronously on the thread that advances the fake clock (as `FakeTimeProvider.Advance`
does) or on a pool thread; both work.

## WakeUpLimiter (SBR-013, SBR-014)

`internal sealed class WakeUpLimiter : IAsyncDisposable`, one instance per tool name (the tool name is not a
parameter; the send delegate closes over it).

```csharp
internal WakeUpLimiter(
    TimeProvider time,                     // see above
    Func<CancellationToken, Task> send,    // sends ONE wake-up message
    Action<Exception> onTrailingFailure)   // called (not thrown) when a trailing send fails; the broker logs there
internal Task AnnounceAsync(CancellationToken cancellationToken)   // one call = one admitted task
public ValueTask DisposeAsync()
internal static readonly TimeSpan Spacing = 500 ms;  internal const int FollowersPerSend = 16;
internal static readonly TimeSpan FlushTimeout = 5 s;
```

- `AnnounceAsync` returns a completed task for a follower; for a leading or count send it completes when `send`
  completes and faults with its exception (the exception propagates unchanged; dirty is set).
- Trailing sends call `send(token)` `ceil(followers/16)` times, one after the other, from the timer callback;
  a failure goes to `onTrailingFailure`, never to a caller. `send` is never called inside the internal lock.
- The token passed to `send` for trailing sends is the limiter's own stop token (cancelled at the end of
  dispose); for leading and count sends it is the caller's token.
- Dispose: runs a scheduled trailing send at once, waits for it and for one under way (at most 5 s measured by
  `time`), cancels the stop token. A second dispose does nothing. After dispose `AnnounceAsync` sends at once
  (no limiting, no timer).
- Thread-safe: any number of concurrent `AnnounceAsync` calls.

```csharp
var time = new FakeTimeProvider();
var sent = 0;
await using var limiter = new WakeUpLimiter(time, _ => { Interlocked.Increment(ref sent); return Task.CompletedTask; }, _ => { });
await limiter.AnnounceAsync(default);        // sent == 1 (first send)
await limiter.AnnounceAsync(default);        // follower, sent == 1
time.Advance(WakeUpLimiter.Spacing);         // trailing send, sent == 2
```

## LeaderMessageCollector (SBR-015, SBR-016)

`internal sealed class LeaderMessageCollector : IAsyncDisposable`

```csharp
internal LeaderMessageCollector(
    TimeProvider time,
    Func<IReadOnlyList<McpTaskSignal>, CancellationToken, Task> send)   // gets the collected signals in arrival order
internal Task AddAsync(McpTaskSignal signal, CancellationToken cancellationToken)
public ValueTask DisposeAsync()
internal static readonly TimeSpan Window = 500 ms;  internal const int MaxSignals = 100;
internal static readonly TimeSpan FlushTimeout = 5 s;
```

- The window starts at the first `AddAsync` while nothing is collected (a timer of `Window`). The send happens
  when the timer fires or at once when the 100th signal arrives (the list passed holds at most 100 entries).
- The returned task completes when the send carrying that signal completes, and faults with that send's
  exception (all callers of one batch get the same exception). The `cancellationToken` only abandons the caller's
  wait (the task is cancelled, the signal is still sent); the token passed to `send` is the collector's own stop
  token. The list passed to `send` is the collector's list: copy it if you keep it.
- Dispose: sends the collected signals at once, waits for them and for sends under way (at most 5 s by `time`),
  cancels the stop token. Second dispose does nothing. `AddAsync` after dispose sends that one signal alone at once.
- Thread-safe; `send` is never called inside the lock; timer callbacks may run on any thread.

```csharp
var batches = new List<int>();
await using var collector = new LeaderMessageCollector(time, (signals, _) => { batches.Add(signals.Count); return Task.CompletedTask; });
var a = collector.AddAsync(new McpTaskSignal(McpTaskSignalKind.TaskQueued, Guid.NewGuid(), ToolName: "t"), default);
time.Advance(LeaderMessageCollector.Window);  // batches == [1], a.IsCompleted
```

## SignalMessages (SBR-006, SBR-017)

`internal static class SignalMessages`

```csharp
internal static IReadOnlyList<ServiceBusMessage> ToLeaderMessages(IReadOnlyList<McpTaskSignal> signals, TimeSpan timeToLive)
internal static IReadOnlyList<McpTaskSignal>? ToSignals(ServiceBusReceivedMessage message)   // null = malformed / not ours
internal static McpTaskSignal? ToSignal(ServiceBusReceivedMessage message)                   // old single-signal format, null = malformed
internal static ServiceBusMessage ToMessage(string sessionId, McpTaskSignal signal, TimeSpan timeToLive)   // old single-signal format
internal static ServiceBusMessage ToMessage(Guid instanceId, McpTaskSignal signal, TimeSpan timeToLive)
internal static ServiceBusMessage ToMessage(McpTaskWork work, TimeSpan timeToLive)           // wake-up: tool name as Subject, no session
internal static McpTaskWork? ToWork(ServiceBusReceivedMessage message)                       // null = no Subject
internal static string SessionId(Guid instanceId)                                            // format D
internal const string SignalsProperty = "mcptasks.signals";  internal const int MaxMessageChars = 32_000;
internal const string LeaderSessionId = "leader";
internal const string KindProperty / TaskIdProperty / RequestIdProperty / ToolNameProperty / ExpiresAtProperty
    // = "mcptasks.kind" / ".taskId" / ".requestId" / ".toolName" / ".expiresAt"
```

- `ToLeaderMessages` returns the messages in order (an empty list gives an empty result): each has `SessionId`
  `leader`, `Subject` `Signals`, `TimeToLive` as given, an empty body and the one application property
  `mcptasks.signals` (a string, format in SBR-017). It splits when the entries would exceed `MaxMessageChars`
  characters (the split is by signal, in order; 100 normal-size signals give one message). It never throws for a
  valid signal. The 100-signal cap is the collector's, not applied here.
- `ToSignals` takes a `ServiceBusReceivedMessage`, reads `ApplicationProperties`, and returns the signals in
  order. A message without `mcptasks.signals` is read as the old single-signal format (a list of one, or null
  when its properties do not parse). Null (never an exception) is the malformed result: empty property, a
  non-string value, an entry with other than five fields, an unknown kind, a bad GUID or time. The caller logs
  and completes such a message.
- Build a received message for the decode path with
  `ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.Empty, messageId: "m", properties: dict, subject: "Signals")`
  where `dict` is an `IDictionary<string, object>` holding `"mcptasks.signals"` -> string. For the old format put
  `mcptasks.kind` (kind name), `mcptasks.taskId` (GUID `D`) and optionally `mcptasks.requestId`,
  `mcptasks.toolName`, `mcptasks.expiresAt` (`O` format) strings in `properties`. To go from `ToLeaderMessages`
  to a received message copy `message.ApplicationProperties` into the `properties` argument.

```csharp
var messages = SignalMessages.ToLeaderMessages([signal], TimeSpan.FromMinutes(10));
var received = ServiceBusModelFactory.ServiceBusReceivedMessage(
    body: BinaryData.Empty, messageId: "m", subject: "Signals",
    properties: messages[0].ApplicationProperties.ToDictionary(p => p.Key, p => p.Value));
var back = SignalMessages.ToSignals(received);   // [signal]
```
