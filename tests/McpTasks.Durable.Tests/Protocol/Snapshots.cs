using System.Text;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>Tasks as the reader would give them, put into the harness for the default owner.</summary>
internal static class Snapshots
{
    public static readonly DateTimeOffset Created = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    public static readonly TimeSpan Ttl = TimeSpan.FromHours(2);

    public const string ElicitationRequest =
        """{"method":"elicitation/create","params":{"mode":"form","message":"Name?","requestedSchema":{"type":"object","properties":{}}}}""";

    public static void Put(
        ProtocolHarness harness,
        Guid taskId,
        ActiveTaskStatus status,
        string? message = null,
        TimeSpan? runningTime = null,
        params Guid[] requests)
    {
        var claimed = status == ActiveTaskStatus.Queued ? (DateTimeOffset?)null : Created.AddSeconds(3);
        var row = new ActiveTaskRow(
            taskId,
            FakeOwnerResolver.Default.Issuer,
            FakeOwnerResolver.Default.Subject,
            status,
            claimed is null ? null : Guid.NewGuid(),
            ProtocolHarness.ToolName,
            "1",
            new byte[] { 1 },
            message,
            Created,
            claimed,
            Created,
            Created + Ttl);
        Add(harness, taskId, new ActiveTaskSnapshot(row)
        {
            RunningTime = runningTime ?? (claimed is null ? null : TimeSpan.FromSeconds(1)),
            InputRequests =
            [
                .. requests.Select(id =>
                    new OutstandingInputRequest(id, Encoding.UTF8.GetBytes(ElicitationRequest))),
            ],
        });
    }

    public static void PutWaiting(ProtocolHarness harness, Guid taskId, params Guid[] requests) =>
        Put(harness, taskId, ActiveTaskStatus.InputRequired, requests: requests);

    public static void PutFinished(
        ProtocolHarness harness,
        Guid taskId,
        TaskTerminalStatus status,
        TaskTerminalReason reason = TaskTerminalReason.None,
        string? message = null,
        string? result = null)
    {
        var row = new FinishedTaskRow(
            taskId,
            FakeOwnerResolver.Default.Issuer,
            FakeOwnerResolver.Default.Subject,
            Guid.NewGuid(),
            ProtocolHarness.ToolName,
            status,
            reason,
            message,
            Created,
            1000,
            2000,
            Created.AddSeconds(30),
            result is null ? null : (ReadOnlyMemory<byte>?)Encoding.UTF8.GetBytes(result),
            Created + Ttl,
            Created + Ttl);
        Add(harness, taskId, new FinishedTaskSnapshot(row) { ResultLifetimeRemaining = TimeSpan.FromHours(1) });
    }

    private static void Add(ProtocolHarness harness, Guid taskId, TaskSnapshot snapshot) =>
        harness.Reader.Put(
            taskId, FakeOwnerResolver.Default.Issuer, FakeOwnerResolver.Default.Subject, snapshot);
}
