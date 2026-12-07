using System.Collections.Concurrent;

namespace McpTasks.Conformance.Harness;

/// <summary>
/// What the suite's tools did, by the key the test passed as argument, and the gates the test opens to
/// let a blocked tool go on. Shared by all instances of one test.
/// </summary>
internal sealed class ToolProbe
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ToolRun>> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new(StringComparer.Ordinal);
    private volatile bool _releaseAll;

    public ToolRun Start(string key, string instance, CancellationToken cancellationToken)
    {
        var run = new ToolRun(instance, cancellationToken);
        _runs.GetOrAdd(key, _ => new ConcurrentQueue<ToolRun>()).Enqueue(run);
        return run;
    }

    public IReadOnlyList<ToolRun> Runs(string key) => _runs.TryGetValue(key, out var runs) ? [.. runs] : [];

    public Task Released(string key)
    {
        var gate = Gate(key);
        if (_releaseAll)
        {
            gate.TrySetResult();
        }

        return gate.Task;
    }

    public void Release(string key) => Gate(key).TrySetResult();

    /// <summary>Lets every tool go on, also those that start later. Used when a test ends.</summary>
    public void ReleaseAll()
    {
        _releaseAll = true;
        foreach (var gate in _gates.Values)
        {
            gate.TrySetResult();
        }
    }

    /// <summary>Waits until the tool has started for this key, and returns that run.</summary>
    public async Task<ToolRun> StartedAsync(string key, TimeSpan? deadline = null)
    {
        var runs = await Eventually.GetAsync(
            () => Task.FromResult(Runs(key)), found => found.Count > 0, $"a tool run for '{key}'", deadline);
        return runs[0];
    }

    private TaskCompletionSource Gate(string key) =>
        _gates.GetOrAdd(key, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>One execution of a suite tool.</summary>
internal sealed class ToolRun
{
    private readonly ConcurrentQueue<string> _answers = new();
    private volatile bool _cancelled;
    private volatile bool _exited;

    public ToolRun(string instance, CancellationToken cancellationToken)
    {
        Instance = instance;
        cancellationToken.Register(() => _cancelled = true);
    }

    /// <summary>The name of the instance that ran the tool.</summary>
    public string Instance { get; }

    /// <summary>Whether the token the tool received was cancelled.</summary>
    public bool Cancelled => _cancelled;

    /// <summary>Whether the tool has returned or thrown.</summary>
    public bool Exited => _exited;

    /// <summary>What the tool got for its input requests, in the order it got it.</summary>
    public IReadOnlyList<string> Answers => [.. _answers];

    public void Answered(string answer) => _answers.Enqueue(answer);

    public void Exit() => _exited = true;

    public override string ToString() =>
        $"run on {Instance} (cancelled: {Cancelled}, exited: {Exited}, answers: [{string.Join(", ", Answers)}])";
}
