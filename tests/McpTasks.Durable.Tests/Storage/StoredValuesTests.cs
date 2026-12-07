using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Storage;

public sealed class StoredValuesTests
{
    [Fact]
    [Trait("Req", "STO-004")]
    public void ActiveStatus_AllMembers_AreExactlyTheThreeStoredValues()
    {
        var stored = Enum.GetValues<ActiveTaskStatus>().Select(s => StoredValues.From(s)).Order(StringComparer.Ordinal);

        Assert.Equal(["input_required", "queued", "working"], stored);
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData(nameof(ActiveTaskStatus.Queued), "queued")]
    [InlineData(nameof(ActiveTaskStatus.Working), "working")]
    [InlineData(nameof(ActiveTaskStatus.InputRequired), "input_required")]
    public void ActiveStatus_EachMember_RoundTripsThroughItsStoredValue(string member, string stored)
    {
        var status = Enum.Parse<ActiveTaskStatus>(member);

        Assert.Equal(stored, StoredValues.From(status));
        Assert.Equal(status, StoredValues.ToActiveTaskStatus(stored));
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("stopping")]
    [InlineData("Queued")]
    [InlineData("")]
    public void ActiveStatus_ValueOutsideTheSet_IsRejected(string stored)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StoredValues.ToActiveTaskStatus(stored));
    }

    [Fact]
    [Trait("Req", "STO-004")]
    public void FinishedStatus_AllMembers_AreExactlyTheThreeStoredValues()
    {
        var stored = Enum.GetValues<TaskTerminalStatus>().Select(s => StoredValues.From(s)).Order(StringComparer.Ordinal);

        Assert.Equal(["cancelled", "completed", "failed"], stored);
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData(TaskTerminalStatus.Completed, "completed")]
    [InlineData(TaskTerminalStatus.Failed, "failed")]
    [InlineData(TaskTerminalStatus.Cancelled, "cancelled")]
    public void FinishedStatus_EachMember_RoundTripsThroughItsStoredValue(TaskTerminalStatus status, string stored)
    {
        Assert.Equal(stored, StoredValues.From(status));
        Assert.Equal(status, StoredValues.ToTerminalStatus(stored));
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData("queued")]
    [InlineData("working")]
    [InlineData("input_required")]
    [InlineData("Completed")]
    [InlineData("")]
    public void FinishedStatus_ValueOutsideTheSet_IsRejected(string stored)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StoredValues.ToTerminalStatus(stored));
    }

    [Fact]
    [Trait("Req", "STO-004")]
    public void TerminalReason_AllMembersButNone_AreExactlyTheSixStoredValues()
    {
        var stored = Enum.GetValues<TaskTerminalReason>()
            .Where(r => r != TaskTerminalReason.None)
            .Select(r => StoredValues.From(r))
            .Order(StringComparer.Ordinal);

        Assert.Equal(["drained", "fenced", "input_timeout", "instance_dead", "tool_error", "ttl"], stored);
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData(TaskTerminalReason.ToolError, "tool_error")]
    [InlineData(TaskTerminalReason.InstanceDead, "instance_dead")]
    [InlineData(TaskTerminalReason.Drained, "drained")]
    [InlineData(TaskTerminalReason.Fenced, "fenced")]
    [InlineData(TaskTerminalReason.Ttl, "ttl")]
    [InlineData(TaskTerminalReason.InputTimeout, "input_timeout")]
    public void TerminalReason_EachReason_RoundTripsThroughItsStoredValue(TaskTerminalReason reason, string stored)
    {
        Assert.Equal(stored, StoredValues.From(reason));
        Assert.Equal(reason, StoredValues.ToTerminalReason(stored));
    }

    [Fact]
    [Trait("Req", "STO-004")]
    public void TerminalReason_None_RoundTripsThroughNull()
    {
        Assert.Null(StoredValues.From(TaskTerminalReason.None));
        Assert.Equal(TaskTerminalReason.None, StoredValues.ToTerminalReason(null));
    }

    [Theory]
    [Trait("Req", "STO-004")]
    [InlineData("none")]
    [InlineData("cancelled")]
    [InlineData("expired")]
    [InlineData("")]
    public void TerminalReason_ValueOutsideTheSet_IsRejected(string stored)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StoredValues.ToTerminalReason(stored));
    }

    [Fact]
    [Trait("Req", "STO-004")]
    public void TerminalReason_UndefinedMember_HasNoStoredValue()
    {
        var undefined = (TaskTerminalReason)(Enum.GetValues<TaskTerminalReason>().Cast<int>().Max() + 1);

        Assert.Throws<ArgumentOutOfRangeException>(() => StoredValues.From(undefined));
    }
}
