using System.IO.Pipes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.PreStop;

/// <summary>
/// Listens for <c>prestop</c> while the host runs and starts the drain. An endpoint that cannot be
/// opened only logs a warning: stopping the host drains too.
/// </summary>
/// <remarks>HST-033, HST-037</remarks>
internal sealed partial class PreStopListener(
    IDrainControl drain,
    IOptions<DurableTasksOptions> options,
    IHostEnvironment environment,
    ILogger<PreStopListener> logger) : IHostedService, IDisposable
{
    private static readonly TimeSpan ConnectionLimit = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stopping = new();
    private Task _listening = Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var endpoint = options.Value.PreStopEndpoint;
        NamedPipeServerStream server;
        try
        {
            endpoint = PreStopChannel.ResolveEndpoint(options.Value, environment);
            server = await PreStopChannel.ListenAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogNotListening(logger, endpoint, exception);
            return;
        }

        var stopping = _stopping.Token;
        _listening = Task.Run(() => ListenAsync(server, endpoint, stopping), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _listening.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends the listening of a host that is disposed without having been stopped.</summary>
    public void Dispose() => _stopping.Cancel();

    private async Task ListenAsync(NamedPipeServerStream server, string endpoint, CancellationToken stopping)
    {
        NamedPipeServerStream? current = server;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    current ??= await PreStopChannel.ListenAsync(endpoint, stopping).ConfigureAwait(false);
                    await current.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                    await ServeAsync(current, stopping).ConfigureAwait(false);
                    current.Disconnect();
                }
                catch (Exception exception) when (!stopping.IsCancellationRequested)
                {
                    // A client that broke off or stayed silent. Start over with a new stream.
                    LogConnectionFailed(logger, endpoint, exception);
                    if (current is not null)
                    {
                        await current.DisposeAsync().ConfigureAwait(false);
                        current = null;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), stopping).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            // The host is stopping.
        }
        finally
        {
            if (current is not null)
            {
                await current.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream connection, CancellationToken stopping)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(ConnectionLimit);

        // Nothing to read: another server probing whether the socket is in use.
        var message = new byte[1];
        if (await connection.ReadAsync(message, limit.Token).ConfigureAwait(false) == 0
            || message[0] != PreStopChannel.DrainRequest)
        {
            return;
        }

        LogDrainRequested(logger);
        drain.BeginDrain();

        message[0] = PreStopChannel.Acknowledgement;
        await connection.WriteAsync(message, limit.Token).ConfigureAwait(false);
        await connection.FlushAsync(limit.Token).ConfigureAwait(false);

        // The client closes first: disconnecting a pipe discards what it has not read yet.
        _ = await connection.ReadAsync(message, limit.Token).ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Not listening for the prestop command on '{Endpoint}'. Stopping the host still drains. " +
            "Set Tasks:PreStopEndpoint if the endpoint is taken or cannot be created.")]
    private static partial void LogNotListening(ILogger logger, string? endpoint, Exception exception);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "A connection on the prestop endpoint '{Endpoint}' failed.")]
    private static partial void LogConnectionFailed(ILogger logger, string endpoint, Exception exception);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Information,
        Message = "The prestop command asked this instance to drain.")]
    private static partial void LogDrainRequested(ILogger logger);
}
