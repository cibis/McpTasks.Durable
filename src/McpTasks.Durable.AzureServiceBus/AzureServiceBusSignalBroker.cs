using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.AzureServiceBus;

/// <summary>
/// <see cref="IMcpTaskSignalBroker"/> on Azure Service Bus: wake-ups on the queue <c>work</c> (receive
/// and delete), signals on the session-enabled queue <c>signals</c> with the instance id as session id,
/// and the leader channel on the fixed session <c>leader</c> of that queue. Creates no entity.
/// </summary>
/// <remarks>HST-045, HST-049, HST-050, SBR-002 to SBR-007, SBR-009 to SBR-012</remarks>
internal sealed class AzureServiceBusSignalBroker : IMcpTaskSignalBroker, IAsyncDisposable, IDisposable
{
    /// <summary>Time to live of a wake-up; the leader re-announces work that waits longer.</summary>
    /// <remarks>SBR-002</remarks>
    internal static readonly TimeSpan WorkTimeToLive = TimeSpan.FromMinutes(10);

    /// <summary>Time to live of a signal when no lease is configured: the default lease.</summary>
    /// <remarks>SBR-004</remarks>
    internal static readonly TimeSpan DefaultSignalTimeToLive = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Time to live of a leader-channel signal: well above the lease, so it survives a leader change;
    /// the leader's 30-minute safety scan covers anything older.
    /// </summary>
    /// <remarks>SBR-010</remarks>
    internal static readonly TimeSpan LeaderTimeToLive = TimeSpan.FromMinutes(10);

    private readonly ServiceBusClient _client;
    private readonly string _workQueue;
    private readonly string _signalQueue;
    private readonly TimeSpan _signalTimeToLive;
    private readonly ILogger _logger;
    private readonly ServiceBusSender _workSender;
    private readonly ServiceBusReceiver _workReceiver;
    private readonly ServiceBusSender _signalSender;
    private readonly TimeProvider _time;
    private readonly LeaderMessageCollector _leaderCollector;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WakeUpLimiter> _wakeUps = new();

    internal AzureServiceBusSignalBroker(
        ServiceBusClient client,
        string workQueue,
        string signalQueue,
        TimeSpan signalTimeToLive,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _leaderCollector = new LeaderMessageCollector(_time, SendLeaderMessagesAsync);
        _client = client;
        _workQueue = workQueue;
        _signalQueue = signalQueue;
        _signalTimeToLive = signalTimeToLive;
        _logger = logger;
        _workSender = client.CreateSender(workQueue);
        _workReceiver = client.CreateReceiver(workQueue, new ServiceBusReceiverOptions
        {
            ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete,
            PrefetchCount = 0,
        });
        _signalSender = client.CreateSender(signalQueue);
    }

    /// <inheritdoc />
    /// <remarks>HST-045, SBR-002, SBR-013</remarks>
    public Task AnnounceWorkAsync(McpTaskWork work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentException.ThrowIfNullOrEmpty(work.ToolName, nameof(work));
        var limiter = _wakeUps.GetOrAdd(
            work.ToolName,
            static (tool, self) => new WakeUpLimiter(
                self._time,
                token => self.SendWakeUpAsync(tool, token),
                ex => Log.TrailingWakeUpFailed(self._logger, tool, ex)),
            this);
        return limiter.AnnounceAsync(cancellationToken);
    }

    private async Task SendWakeUpAsync(string toolName, CancellationToken cancellationToken)
    {
        try
        {
            await _workSender.SendMessageAsync(
                SignalMessages.ToMessage(new McpTaskWork(toolName), WorkTimeToLive), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_workQueue, "a queue without sessions", ex);
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxWait"/> is not positive.</exception>
    /// <remarks>HST-045, SBR-003</remarks>
    public async Task<McpTaskWork?> ReceiveWorkAsync(TimeSpan maxWait, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxWait, TimeSpan.Zero);
        ServiceBusReceivedMessage? message;
        try
        {
            message = await _workReceiver.ReceiveMessageAsync(maxWait, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_workQueue, "a queue without sessions", ex);
        }

        if (message is null)
        {
            return null;
        }

        var work = SignalMessages.ToWork(message);
        if (work is null)
        {
            Log.MalformedMessage(_logger, _workQueue, message.MessageId);
        }

        return work;
    }

    /// <inheritdoc />
    /// <remarks>HST-045, SBR-004</remarks>
    public async Task SendAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        try
        {
            await _signalSender.SendMessageAsync(
                SignalMessages.ToMessage(instanceId, signal, _signalTimeToLive),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_signalQueue, "a session-enabled queue", ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>HST-045, SBR-005, SBR-012</remarks>
    public async Task<IAsyncDisposable> SubscribeAsync(
        Guid instanceId,
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onSignal);
        var sessionId = SignalMessages.SessionId(instanceId);

        // Fails here, not later in the processor's error handler, when the queue is missing or has no sessions.
        try
        {
            var probe = await _client.AcceptSessionAsync(_signalQueue, sessionId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await probe.DisposeAsync().ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_signalQueue, "a session-enabled queue", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw MissingEntity(_signalQueue, "a session-enabled queue", ex);
        }

        await OpenSendersAsync(cancellationToken).ConfigureAwait(false);

        var processor = _client.CreateSessionProcessor(_signalQueue, new ServiceBusSessionProcessorOptions
        {
            ReceiveMode = ServiceBusReceiveMode.PeekLock,
            AutoCompleteMessages = false,
            PrefetchCount = 0,
            MaxConcurrentSessions = 1,
            MaxConcurrentCallsPerSession = 1,
            SessionIds = { sessionId },
        });
        var subscription = new SignalSubscription(processor, onSignal, _signalQueue, _logger);
        await subscription.StartAsync(cancellationToken).ConfigureAwait(false);
        return subscription;
    }

    /// <inheritdoc />
    /// <remarks>HST-049, SBR-010, SBR-015</remarks>
    public Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return _leaderCollector.AddAsync(signal, cancellationToken);
    }

    private async Task SendLeaderMessagesAsync(IReadOnlyList<McpTaskSignal> signals, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var message in SignalMessages.ToLeaderMessages(signals, LeaderTimeToLive))
            {
                await _signalSender.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_signalQueue, "a session-enabled queue", ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>HST-050, SBR-011</remarks>
    public async Task<IAsyncDisposable> SubscribeLeaderAsync(
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onSignal);

        // One attempt here: fails the call when the queue is missing or has no sessions (SBR-007), and
        // keeps the session when it is free. A session another subscriber holds gives null.
        ServiceBusSessionReceiver? receiver;
        try
        {
            receiver = await LeaderSubscription.TryAcceptAsync(_client, _signalQueue, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_signalQueue, "a session-enabled queue", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw MissingEntity(_signalQueue, "a session-enabled queue", ex);
        }

        var subscription = new LeaderSubscription(_client, _signalQueue, onSignal, _logger);
        subscription.Start(receiver);
        return subscription;
    }

    /// <summary>Closes the senders, the receiver and the client.</summary>
    /// <remarks>SBR-009</remarks>
    public async ValueTask DisposeAsync()
    {
        // Pending wake-ups and leader signals are sent first (bounded wait), then the links close (SBR-014, SBR-016).
        foreach (var limiter in _wakeUps.Values)
        {
            await limiter.DisposeAsync().ConfigureAwait(false);
        }

        await _leaderCollector.DisposeAsync().ConfigureAwait(false);
        await _workSender.DisposeAsync().ConfigureAwait(false);
        await _workReceiver.DisposeAsync().ConfigureAwait(false);
        await _signalSender.DisposeAsync().ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Closes the senders, the receiver and the client, for a container disposed synchronously.</summary>
    /// <remarks>SBR-009</remarks>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // Opens the links of both senders here, on the subscriber's thread and without a deadline, so the
    // first send of a request (5 s, PRO-075) pays no connection, authorization or link set-up. Creating
    // a batch opens the link to learn the size limit; an open link makes it return at once (SBR-012).
    private async Task OpenSendersAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var work = await _workSender.CreateMessageBatchAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_workQueue, "a queue without sessions", ex);
        }

        try
        {
            using var signals = await _signalSender.CreateMessageBatchAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            throw MissingEntity(_signalQueue, "a session-enabled queue", ex);
        }
    }

    private static InvalidOperationException MissingEntity(string entity, string kind, Exception inner) =>
        new($"The Service Bus entity '{entity}' does not exist or is not {kind}. The broker creates no " +
            "entities: create it with the infrastructure (Bicep) before the server starts.", inner);
}
