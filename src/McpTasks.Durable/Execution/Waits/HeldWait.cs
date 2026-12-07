namespace McpTasks.Durable.Execution.Waits;

/// <summary>
/// A task with at least one request whose answer has not been released. Its state is guarded by the
/// <see cref="HeldWaitInput"/> that holds it.
/// </summary>
/// <remarks>EXE-020, EXE-023, EXE-024</remarks>
internal sealed class HeldWait
{
    private readonly Dictionary<Guid, HeldRequest> _requests = [];

    /// <summary>Changed only while the task's write lock is held.</summary>
    public IReadOnlyCollection<HeldRequest> Requests => _requests.Values;

    public bool AllAnswered => _requests.Values.All(request => request.IsAnswered);

    /// <summary>The input timeout move is issued; nothing is released any more.</summary>
    public bool IsTimingOut { get; set; }

    /// <summary>A delivery holds a running slot and is under way.</summary>
    public bool IsResuming { get; set; }

    /// <summary>The "resuming shortly" status message is stored.</summary>
    public bool NoticeWritten { get; set; }

    /// <summary>A write of that message is under way.</summary>
    public bool NoticePending { get; set; }

    /// <summary>When that message was last tried (monotonic).</summary>
    public long? NoticeAttempt { get; set; }

    /// <summary>Ends the wait after <c>MaxInputWait</c>.</summary>
    public ITimer? Timer { get; set; }

    public HeldRequest Add(Guid requestId)
    {
        if (!_requests.TryGetValue(requestId, out var request))
        {
            request = new HeldRequest(requestId);
            _requests.Add(requestId, request);
        }

        // An unanswered request replaced whatever message the task had.
        NoticeWritten = false;
        NoticeAttempt = null;
        return request;
    }

    public HeldRequest? Find(Guid requestId) => _requests.GetValueOrDefault(requestId);
}
