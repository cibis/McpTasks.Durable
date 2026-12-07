using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>
/// The read path without a database. A test puts the rows it needs; the reader is owner-filtered, as
/// the contract requires.
/// </summary>
internal sealed class FakeTaskReader(CallLog log) : ITaskReader
{
    private readonly ConcurrentDictionary<Guid, (string Issuer, string Subject, TaskSnapshot Snapshot)> _tasks =
        new();

    /// <summary>When set, every read fails with it.</summary>
    public Exception? Failure { get; set; }

    /// <summary>When set, answers every read in place of the stored rows; gets the caller's token.</summary>
    public Func<CancellationToken, Task<TaskSnapshot?>>? OnGet { get; set; }

    public void Put(Guid taskId, string issuer, string subject, TaskSnapshot snapshot) =>
        _tasks[taskId] = (issuer, subject, snapshot);

    public Task<TaskSnapshot?> GetAsync(
        Guid taskId,
        string ownerIssuer,
        string ownerSubject,
        CancellationToken cancellationToken)
    {
        log.Record(Calls.ReaderGet, taskId, ownerIssuer, ownerSubject);
        if (Failure is { } failure)
        {
            return Task.FromException<TaskSnapshot?>(failure);
        }

        if (OnGet is { } read)
        {
            return read(cancellationToken);
        }

        var found = _tasks.TryGetValue(taskId, out var task)
            && task.Issuer == ownerIssuer
            && task.Subject == ownerSubject;
        return Task.FromResult(found ? task.Snapshot : null);
    }
}

/// <summary>The cached admission statistics the test sets; none until it does.</summary>
internal sealed class FakeAdmissionStatistics(CallLog log) : IAdmissionStatisticsSource
{
    private volatile Reading? _latest;

    /// <summary>
    /// Statistics with this queue depth and this many claims in the 15-minute window.
    /// </summary>
    public void Set(long depth, long claims, TimeSpan age = default) =>
        _latest = new Reading(
            new QueueStatistics(depth, depth > 0 ? TimeSpan.FromSeconds(1) : null, claims, claims, DateTimeOffset.UnixEpoch),
            age);

    public bool TryGetLatest([NotNullWhen(true)] out QueueStatistics? statistics, out TimeSpan age)
    {
        log.Record(Calls.StatisticsSource);
        var latest = _latest;
        statistics = latest?.Statistics;
        age = latest?.Age ?? TimeSpan.Zero;
        return statistics is not null;
    }

    private sealed record Reading(QueueStatistics Statistics, TimeSpan Age);
}

/// <summary>An owner resolver the test controls; by default every request has one owner.</summary>
internal sealed class FakeOwnerResolver(CallLog log) : IMcpTaskOwnerResolver
{
    public static McpTaskOwner Default { get; } = new("https://issuer.example", "alice");

    public Func<MessageContext, McpTaskOwner> OnResolve { get; set; } = static _ => Default;

    public ValueTask<McpTaskOwner> ResolveOwnerAsync(MessageContext context, CancellationToken cancellationToken)
    {
        log.Record(Calls.ResolveOwner, context);
        return ValueTask.FromResult(OnResolve(context));
    }
}
