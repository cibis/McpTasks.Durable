using System.Text.Json.Nodes;
using System.Threading.Channels;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Protocol.Replay;

/// <summary>
/// The in-memory transport of one run: it carries the one replayed call in, and its reply and the
/// tool's progress out.
/// </summary>
/// <remarks>PRO-050, PRO-055</remarks>
internal sealed class ReplayTransport(IProgress<string> status) : ITransport
{
    private readonly Channel<JsonRpcMessage> _toServer = Channel.CreateUnbounded<JsonRpcMessage>();
    private readonly TaskCompletionSource<JsonRpcMessage> _reply =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string? SessionId => null;

    public ChannelReader<JsonRpcMessage> MessageReader => _toServer.Reader;

    /// <summary>The response or error answering the call.</summary>
    public Task<JsonRpcMessage> Reply => _reply.Task;

    public void Send(JsonRpcRequest request) => _toServer.Writer.TryWrite(request);

    public void Complete() => _toServer.Writer.TryComplete();

    public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        switch (message)
        {
            case JsonRpcResponse or JsonRpcError:
                _reply.TrySetResult(message);
                break;

            case JsonRpcNotification { Method: NotificationMethods.ProgressNotification } progress
                when progress.Params is JsonObject parameters
                    && parameters["message"] is JsonValue value
                    && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrEmpty(text):
                status.Report(text);
                break;

            default:
                // Nothing else of a run has a reader.
                break;
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Complete();
        return ValueTask.CompletedTask;
    }
}
