using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using McpTasks.Durable.Protocol.Replay;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>
/// The library's <see cref="IMcpTaskStore"/>. It serves two callers: the SDK's <c>tasks/*</c>
/// handlers, for a client's request, and the SDK's task filter running a replayed call, whose outcome
/// and input requests belong to the invoker. It never writes a task's outcome itself.
/// </summary>
/// <remarks>
/// It also holds what ties a call of the SDK to its caller: the runs of this instance, the request
/// objects of their replayed calls and the client request of the current flow.
/// <para>PRO-020, PRO-030, PRO-040, PRO-050, PRO-052, PRO-054</para>
/// </remarks>
internal sealed class DurableTaskStore : IMcpTaskStore
{
    private readonly ConcurrentDictionary<string, ReplayRun> _runs = new(StringComparer.Ordinal);

    // Keyed by object identity: only a request this process built can be in it.
    private readonly ConditionalWeakTable<JsonRpcRequest, ReplayRun> _requests = [];

    private readonly AsyncLocal<ReplayRun?> _currentRun = new();
    private readonly AsyncLocal<ClientRequest?> _clientRequest = new();

    public event Action<InputResponseReceivedEventArgs>? InputResponseReceived;

    /// <summary>The run whose replayed call is being processed on this execution flow.</summary>
    public ReplayRun? CurrentRun
    {
        get => _currentRun.Value;
        set => _currentRun.Value = value;
    }

    /// <summary>The client's <c>tasks/*</c> request being handled on this execution flow.</summary>
    public ClientRequest? ClientRequest
    {
        get => _clientRequest.Value;
        set => _clientRequest.Value = value;
    }

    public void Add(ReplayRun run, JsonRpcRequest replayed)
    {
        if (!_runs.TryAdd(run.TaskId, run))
        {
            throw new InvalidOperationException($"Task '{run.TaskId}' is already running on this instance.");
        }

        _requests.Add(replayed, run);
    }

    public void Remove(ReplayRun run) => _runs.TryRemove(new KeyValuePair<string, ReplayRun>(run.TaskId, run));

    /// <summary>The run this request is the replayed call of; null for any request of a client.</summary>
    /// <remarks>PRO-050</remarks>
    public ReplayRun? RunOf(JsonRpcRequest request) => _requests.TryGetValue(request, out var run) ? run : null;

    /// <summary>Only a replayed call gets here, and its task already exists.</summary>
    /// <remarks>PRO-050</remarks>
    public Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken = default)
    {
        var run = CurrentRun
            ?? throw new InvalidOperationException("A task is created only for the replayed call of a claimed task.");
        run.Created = true;
        var now = DateTimeOffset.UtcNow; // Seen only by the invoker, which ignores it.
        return Task.FromResult(new McpTaskInfo(run.TaskId, McpTaskStatus.Working, now, now));
    }

    /// <remarks>PRO-011, PRO-020, PRO-021</remarks>
    public Task<McpTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        var request = RequireClientRequest();
        return request.Handlers.GetAsync(request.Context, taskId, cancellationToken);
    }

    public Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken = default)
    {
        End(taskId, new ReplayOutcome(ReplayOutcomeKind.Completed, JsonSerializer.SerializeToUtf8Bytes(result)));
        return Task.CompletedTask;
    }

    public Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken = default)
    {
        End(taskId, new ReplayOutcome(ReplayOutcomeKind.Failed, JsonSerializer.SerializeToUtf8Bytes(error)));
        return Task.CompletedTask;
    }

    /// <summary>A client's <c>tasks/cancel</c>, or a run that ended as cancelled.</summary>
    /// <remarks>PRO-040, PRO-041, PRO-052</remarks>
    public Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (ClientRequest is { } request)
        {
            return request.Handlers.CancelAsync(request.Context, taskId, cancellationToken);
        }

        return Task.FromResult(End(taskId, new ReplayOutcome(ReplayOutcomeKind.Cancelled, [])));
    }

    /// <remarks>PRO-030, PRO-031, PRO-032, PRO-033</remarks>
    public Task ResolveInputRequestsAsync(
        string taskId,
        IDictionary<string, InputResponse> inputResponses,
        CancellationToken cancellationToken = default)
    {
        var request = RequireClientRequest();
        return request.Handlers.UpdateAsync(request.Context, taskId, inputResponses, cancellationToken);
    }

    /// <summary>
    /// A running tool asks for input. Returns once each request has had its answer, or
    /// <c>cancel</c>, raised through <see cref="InputResponseReceived"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The client did not declare support for a request. Nothing is stored, and the SDK passes the
    /// exception to the waiting call of the tool.
    /// </exception>
    /// <remarks>PRO-054, PRO-058</remarks>
    public Task SetInputRequestsAsync(
        string taskId,
        IDictionary<string, InputRequest> inputRequests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputRequests);
        if (_runs.TryGetValue(taskId, out var run))
        {
            foreach (var request in inputRequests.Values)
            {
                InputSupport.Require(run.ClientCapabilities, request);
            }
        }

        return Task.WhenAll(inputRequests.Select(
            pair => AnswerAsync(run, taskId, pair.Key, pair.Value, cancellationToken)));
    }

    private ClientRequest RequireClientRequest() =>
        ClientRequest
        ?? throw new InvalidOperationException("This operation needs the client request it serves.");

    private async Task AnswerAsync(
        ReplayRun? run,
        string taskId,
        string key,
        InputRequest request,
        CancellationToken cancellationToken)
    {
        var response = run is null
            ? ReplayInput.Cancelled()
            : await ReplayInput.RequestAsync(run, key, request, cancellationToken).ConfigureAwait(false);
        InputResponseReceived?.Invoke(new InputResponseReceivedEventArgs
        {
            TaskId = taskId,
            RequestId = key,
            Response = response,
        });
    }

    private bool End(string taskId, ReplayOutcome outcome) =>
        _runs.TryGetValue(taskId, out var run) && run.TryEnd(outcome);
}
