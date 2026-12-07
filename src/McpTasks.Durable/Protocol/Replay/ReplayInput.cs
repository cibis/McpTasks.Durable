using System.Text.Json;
using McpTasks.Durable.Protocol.Pipeline;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Protocol.Replay;

/// <summary>Passes one input request of a running tool to the task input contract.</summary>
/// <remarks>PRO-054, PRO-056</remarks>
internal static class ReplayInput
{
    /// <summary>The answer <c>{"action":"cancel"}</c>, which ends a wait that gets no other.</summary>
    public static InputResponse Cancelled() => InputResponse.FromElicitResult(new ElicitResult { Action = "cancel" });

    /// <exception cref="OperationCanceledException">The tool cancelled its own wait.</exception>
    public static async Task<InputResponse> RequestAsync(
        ReplayRun run,
        string key,
        InputRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!TaskIds.TryParse(key, out var requestId))
            {
                throw new InvalidOperationException("The SDK's input request key is not 32 hexadecimal characters.");
            }

            var answer = await run.Input
                .RequestAsync(
                    requestId,
                    JsonSerializer.SerializeToUtf8Bytes(request, McpJsonUtilities.DefaultOptions),
                    cancellationToken)
                .ConfigureAwait(false);
            if (answer is { } stored)
            {
                return JsonSerializer.Deserialize<InputResponse>(stored.Span, McpJsonUtilities.DefaultOptions)
                    ?? Cancelled();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            run.Logger.InputRequestFailed(run.TaskId, exception);
        }

        return Cancelled();
    }
}
