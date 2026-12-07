using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Storage;

public sealed class MoveRequestTests
{
    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData(TaskTerminalReason.ToolError)]
    [InlineData(TaskTerminalReason.InstanceDead)]
    [InlineData(TaskTerminalReason.Drained)]
    [InlineData(TaskTerminalReason.Fenced)]
    [InlineData(TaskTerminalReason.Ttl)]
    [InlineData(TaskTerminalReason.InputTimeout)]
    public void Create_FailedWithAReason_KeepsStatusAndReason(TaskTerminalReason reason)
    {
        var request = Create(TaskTerminalStatus.Failed, reason);

        Assert.Equal(TaskTerminalStatus.Failed, request.Status);
        Assert.Equal(reason, request.Reason);
    }

    [Fact]
    [Trait("Req", "STO-004")]
    public void Create_FailedWithoutAReason_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => Create(TaskTerminalStatus.Failed, TaskTerminalReason.None));
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData(TaskTerminalStatus.Completed)]
    [InlineData(TaskTerminalStatus.Cancelled)]
    public void Create_NotFailedWithoutAReason_IsAccepted(TaskTerminalStatus status)
    {
        var request = Create(status, TaskTerminalReason.None);

        Assert.Equal(status, request.Status);
        Assert.Equal(TaskTerminalReason.None, request.Reason);
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [MemberData(nameof(NotFailedWithAReason))]
    public void Create_NotFailedWithAReason_IsRejected(TaskTerminalStatus status, TaskTerminalReason reason)
    {
        Assert.Throws<ArgumentException>(() => Create(status, reason));
    }

    public static TheoryData<TaskTerminalStatus, TaskTerminalReason> NotFailedWithAReason()
    {
        var data = new TheoryData<TaskTerminalStatus, TaskTerminalReason>();
        foreach (var status in new[] { TaskTerminalStatus.Completed, TaskTerminalStatus.Cancelled })
        {
            foreach (var reason in Enum.GetValues<TaskTerminalReason>().Where(r => r != TaskTerminalReason.None))
            {
                data.Add(status, reason);
            }
        }

        return data;
    }

    private static MoveRequest Create(TaskTerminalStatus status, TaskTerminalReason reason) =>
        new(
            StorageIds.NewTaskId(),
            status,
            reason,
            statusMessage: null,
            result: null,
            ownerInstanceId: null,
            taskTtl: TimeSpan.FromHours(24),
            finishedRetention: TimeSpan.FromHours(24));
}
