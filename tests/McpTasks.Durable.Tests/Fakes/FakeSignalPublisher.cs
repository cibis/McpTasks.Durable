using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// A signal publisher (CTL-051) that records every call, with the token it was given. The hooks decide
/// what a call does: complete (default), throw, or wait for its token.
/// </summary>
internal sealed class FakeSignalPublisher(CallLog log, bool enabled = true) : ISignalPublisher
{
    public const string Announce = "Publisher.AnnounceWorkAsync";
    public const string Notify = "Publisher.NotifyAsync";

    public bool IsEnabled => enabled;

    /// <summary>Gets the tool name and the call's token.</summary>
    public Func<string, CancellationToken, Task> OnAnnounce { get; set; } = static (_, _) => Task.CompletedTask;

    /// <summary>Gets the instance, the signal and the call's token.</summary>
    public Func<Guid, McpTaskSignal, CancellationToken, Task> OnNotify { get; set; } =
        static (_, _, _) => Task.CompletedTask;

    public IReadOnlyList<string> Announced => [.. log.Of(Announce).Select(c => c.Argument<string>(0))];

    public IReadOnlyList<(Guid InstanceId, McpTaskSignal Signal)> Notified =>
        [.. log.Of(Notify).Select(c => (c.Argument<Guid>(0), c.Argument<McpTaskSignal>(1)))];

    public Task AnnounceWorkAsync(string toolName, CancellationToken cancellationToken)
    {
        log.Record(Announce, toolName, cancellationToken);
        return OnAnnounce(toolName, cancellationToken);
    }

    public Task NotifyAsync(Guid instanceId, McpTaskSignal signal, CancellationToken cancellationToken)
    {
        log.Record(Notify, instanceId, signal, cancellationToken);
        return OnNotify(instanceId, signal, cancellationToken);
    }

    public const string ToLeader = "Publisher.SendToLeaderAsync";
    public const string Enqueued = "Publisher.TaskEnqueued";

    /// <summary>Gets the signal and the call's token.</summary>
    public Func<McpTaskSignal, CancellationToken, Task> OnSendToLeader { get; set; } =
        static (_, _) => Task.CompletedTask;

    public IReadOnlyList<McpTaskSignal> SentToLeader =>
        [.. log.Of(ToLeader).Select(c => c.Argument<McpTaskSignal>(0))];

    public int EnqueuedCalls => log.Count(Enqueued);

    public Task SendToLeaderAsync(McpTaskSignal signal, CancellationToken cancellationToken)
    {
        log.Record(ToLeader, signal, cancellationToken);
        return OnSendToLeader(signal, cancellationToken);
    }

    public void TaskEnqueued() => log.Record(Enqueued);

    /// <summary>A hook that waits until the call's token is cancelled, then throws as a cancelled call.</summary>
    public static async Task HangAsync(CancellationToken cancellationToken) =>
        await Task.Delay(Timeout.Infinite, cancellationToken);
}
