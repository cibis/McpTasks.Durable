using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.AzureServiceBus;

/// <summary>
/// Receives the leader channel: holds the session lock of the fixed leader session of the signal queue,
/// so at most one subscriber in the deployment receives. A subscriber that cannot lock the session tries
/// again every <see cref="AcceptRetryInterval"/> and takes over when the holder releases it or its lock
/// expires. A message is completed after the handler returns and abandoned when it throws.
/// </summary>
/// <remarks>HST-050, SBR-011</remarks>
internal sealed class LeaderSubscription : IAsyncDisposable
{
    /// <summary>The interval between attempts to lock a session another subscriber holds.</summary>
    /// <remarks>SBR-011</remarks>
    internal static readonly TimeSpan AcceptRetryInterval = TimeSpan.FromSeconds(5);

    /// <summary>The interval between session lock renewals; well under the queue's 30 s lock duration.</summary>
    /// <remarks>SBR-011</remarks>
    internal static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ReceiveWait = TimeSpan.FromSeconds(10);

    private readonly ServiceBusClient _client;
    private readonly string _queue;
    private readonly Func<McpTaskSignal, CancellationToken, Task> _onSignal;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private int _disposed;

    internal LeaderSubscription(
        ServiceBusClient client,
        string queue,
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        ILogger logger)
    {
        _client = client;
        _queue = queue;
        _onSignal = onSignal;
        _logger = logger;
    }

    /// <summary>
    /// Tries once to lock the leader session. Null when another subscriber holds it; throws when the
    /// queue is missing or not session-enabled, or on any other error.
    /// </summary>
    /// <remarks>SBR-007, SBR-011</remarks>
    internal static async Task<ServiceBusSessionReceiver?> TryAcceptAsync(
        ServiceBusClient client,
        string queue,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.AcceptSessionAsync(
                queue,
                SignalMessages.LeaderSessionId,
                new ServiceBusSessionReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock, PrefetchCount = 0 },
                cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceBusException ex) when (ex.Reason is ServiceBusFailureReason.SessionCannotBeLocked
                                                 or ServiceBusFailureReason.ServiceTimeout)
        {
            return null;
        }
    }

    /// <summary>Starts the receive loop, with the session already locked or not.</summary>
    internal void Start(ServiceBusSessionReceiver? receiver) =>
        _loop = Task.Run(() => RunAsync(receiver, _stop.Token), CancellationToken.None);

    /// <summary>
    /// Stops receiving (a message being handled finishes first) and closes the session, which releases
    /// the leader channel to a waiting subscriber. A second dispose does nothing.
    /// </summary>
    /// <remarks>HST-050, SBR-011</remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }
    }

    private async Task RunAsync(ServiceBusSessionReceiver? receiver, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            receiver ??= await AcceptQuietlyAsync(stop).ConfigureAwait(false);
            if (receiver is null)
            {
                if (!await DelayAsync(AcceptRetryInterval, stop).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            Log.LeaderSessionAcquired(_logger, SignalMessages.LeaderSessionId, _queue);
            await HoldAsync(receiver, stop).ConfigureAwait(false);
            await CloseAsync(receiver).ConfigureAwait(false);
            receiver = null;
            Log.LeaderSessionReleased(_logger, SignalMessages.LeaderSessionId, _queue);
        }

        if (receiver is not null)
        {
            await CloseAsync(receiver).ConfigureAwait(false);
        }
    }

    private async Task<ServiceBusSessionReceiver?> AcceptQuietlyAsync(CancellationToken stop)
    {
        try
        {
            return await TryAcceptAsync(_client, _queue, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return null;
        }
#pragma warning disable CA1031 // The loop keeps trying; the error is logged.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.ReceiveError(_logger, _queue, "AcceptSession", ex);
            return null;
        }
    }

    /// <summary>Receives while the session lock holds; returns when stopped or when the lock is lost.</summary>
    private async Task HoldAsync(ServiceBusSessionReceiver receiver, CancellationToken stop)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var renewal = RenewAsync(receiver, held);
        try
        {
            while (!held.IsCancellationRequested)
            {
                var message = await receiver.ReceiveMessageAsync(ReceiveWait, held.Token).ConfigureAwait(false);
                if (message is not null)
                {
                    await HandleAsync(receiver, message, stop).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (held.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // The session is released and locked again; the error is logged.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.ReceiveError(_logger, _queue, "Receive", ex);
        }
        finally
        {
            await held.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
        }
    }

    private async Task RenewAsync(ServiceBusSessionReceiver receiver, CancellationTokenSource held)
    {
        try
        {
            while (true)
            {
                await Task.Delay(RenewInterval, held.Token).ConfigureAwait(false);
                await receiver.RenewSessionLockAsync(held.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (held.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // A lost lock releases the session; the loop locks it again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.ReceiveError(_logger, _queue, "RenewSessionLock", ex);
            await held.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(ServiceBusSessionReceiver receiver, ServiceBusReceivedMessage message, CancellationToken stop)
    {
        var signals = SignalMessages.ToSignals(message);
        if (signals is null)
        {
            Log.MalformedMessage(_logger, _queue, message.MessageId);
            await receiver.CompleteMessageAsync(message, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        // In order; the message is completed only after every handler returned (SBR-005). A failure
        // abandons it, and the redelivery runs the handlers that already returned again (idempotent, HST-045).
        foreach (var signal in signals)
        {
            try
            {
                await _onSignal(signal, stop).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Any handler failure abandons the message, so it is delivered again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log.SignalHandlerFailed(_logger, signal.TaskId, ex);
                await receiver.AbandonMessageAsync(message, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }

        await receiver.CompleteMessageAsync(message, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task CloseAsync(ServiceBusSessionReceiver receiver)
    {
        try
        {
            await receiver.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Closing a session whose link already failed; its lock expires on its own.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.ReceiveError(_logger, _queue, "CloseSession", ex);
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken stop)
    {
        try
        {
            await Task.Delay(delay, stop).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
