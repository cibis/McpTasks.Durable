using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>One call of the invoker. The tool runs until the test ends it.</summary>
internal sealed class ToolRun(
    ClaimedTask task,
    IProgress<string> status,
    ITaskInput input,
    CancellationToken cancellationToken)
{
    private readonly TaskCompletionSource<ToolOutcome> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ClaimedTask Task { get; } = task;

    public IProgress<string> Status { get; } = status;

    public ITaskInput Input { get; } = input;

    public CancellationToken Token { get; } = cancellationToken;

    public Task<ToolOutcome> Completion => _completion.Task;

    public void Return(ToolOutcome outcome) => _completion.TrySetResult(outcome);

    public void Return(ReadOnlyMemory<byte> result) => Return(new ToolOutcome(result));

    public void Throw(Exception exception) => _completion.TrySetException(exception);
}

/// <summary>
/// Records each call. By default a tool runs until the test ends its <see cref="ToolRun"/>, whether
/// or not its token is cancelled; <see cref="OnInvoke"/> replaces that.
/// </summary>
internal sealed class FakeToolInvoker(CallLog log) : ITaskToolInvoker
{
    private readonly Lock _gate = new();
    private readonly List<ToolRun> _runs = [];
    private int _active;
    private int _peak;

    public Func<ToolRun, Task<ToolOutcome>> OnInvoke { get; set; } = static run => run.Completion;

    public IReadOnlyList<ToolRun> Runs
    {
        get
        {
            lock (_gate)
            {
                return [.. _runs];
            }
        }
    }

    /// <summary>The most calls that were in progress at one time.</summary>
    public int Peak
    {
        get
        {
            lock (_gate)
            {
                return _peak;
            }
        }
    }

    public ToolRun? RunOf(Guid taskId) => Runs.FirstOrDefault(r => r.Task.TaskId == taskId);

    public async Task<ToolOutcome> InvokeAsync(
        ClaimedTask task,
        IProgress<string> status,
        ITaskInput input,
        CancellationToken cancellationToken)
    {
        var run = new ToolRun(task, status, input, cancellationToken);
        lock (_gate)
        {
            _runs.Add(run);
            _peak = Math.Max(_peak, ++_active);
        }

        log.Record(Calls.Invoke, task);
        try
        {
            return await OnInvoke(run);
        }
        finally
        {
            lock (_gate)
            {
                _active--;
            }

            log.Record(Calls.Invoke + " ended", task);
        }
    }
}
