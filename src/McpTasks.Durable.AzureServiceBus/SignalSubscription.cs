using Azure.Messaging.ServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.AzureServiceBus;

/// <summary>
/// Receives the signals of one instance: a session processor limited to its session. A message is
/// completed after the handler returns and abandoned when it throws (at least once).
/// </summary>
/// <remarks>SBR-005</remarks>
internal sealed class SignalSubscription : IAsyncDisposable
{
    private readonly ServiceBusSessionProcessor _processor;
    private readonly Func<McpTaskSignal, CancellationToken, Task> _onSignal;
    private readonly string _entityPath;
    private readonly ILogger _logger;
    private int _disposed;

    internal SignalSubscription(
        ServiceBusSessionProcessor processor,
        Func<McpTaskSignal, CancellationToken, Task> onSignal,
        string entityPath,
        ILogger logger)
    {
        _processor = processor;
        _onSignal = onSignal;
        _entityPath = entityPath;
        _logger = logger;
        _processor.ProcessMessageAsync += OnMessageAsync;
        _processor.ProcessErrorAsync += OnErrorAsync;
    }

    internal Task StartAsync(CancellationToken cancellationToken) =>
        _processor.StartProcessingAsync(cancellationToken);

    /// <summary>Stops receiving; a message being handled is finished first.</summary>
    /// <remarks>SBR-005</remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _processor.StopProcessingAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _processor.ProcessMessageAsync -= OnMessageAsync;
            _processor.ProcessErrorAsync -= OnErrorAsync;
            await _processor.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task OnMessageAsync(ProcessSessionMessageEventArgs args)
    {
        var signal = SignalMessages.ToSignal(args.Message);
        if (signal is null)
        {
            Log.MalformedMessage(_logger, _entityPath, args.Message.MessageId);
            await args.CompleteMessageAsync(args.Message, args.CancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await _onSignal(signal, args.CancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Any handler failure abandons the message, so it is delivered again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.SignalHandlerFailed(_logger, signal.TaskId, ex);
            await args.AbandonMessageAsync(args.Message, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await args.CompleteMessageAsync(args.Message, args.CancellationToken).ConfigureAwait(false);
    }

    private Task OnErrorAsync(ProcessErrorEventArgs args)
    {
        Log.ReceiveError(_logger, args.EntityPath, args.ErrorSource.ToString(), args.Exception);
        return Task.CompletedTask;
    }
}
