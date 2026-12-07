using McpTasks.Durable.Execution.Contracts;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Protocol.Replay;

/// <summary>One run of a claimed task by replaying its stored call.</summary>
/// <remarks>PRO-050</remarks>
internal sealed class ReplayRun(string taskId, ITaskInput input, ILogger logger, CancellationToken token)
{
    private readonly TaskCompletionSource<ReplayOutcome> _outcome =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string TaskId { get; } = taskId;

    public ITaskInput Input { get; } = input;

    public ILogger Logger { get; } = logger;

    /// <summary>The invoker's token.</summary>
    public CancellationToken Token { get; } = token;

    /// <summary>The SDK asked the store to create the task of this run, so an outcome will follow.</summary>
    public bool Created { get; set; }

    /// <summary>
    /// What the client declared on the call that created the task, as the in-process server reads it
    /// from the stored request. Null until the replayed call arrives.
    /// </summary>
    /// <remarks>PRO-058</remarks>
    public ClientCapabilities? ClientCapabilities { get; set; }

    public Task<ReplayOutcome> Outcome => _outcome.Task;

    public bool TryEnd(ReplayOutcome outcome) => _outcome.TrySetResult(outcome);
}
