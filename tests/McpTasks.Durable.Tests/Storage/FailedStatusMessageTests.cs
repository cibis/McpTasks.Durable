using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Storage;

/// <summary>The status message a task is read with (STO-051).</summary>
public sealed class FailedStatusMessageTests
{
    public static TheoryData<string, string, string?> ReasonsWithoutAMessage()
    {
        var texts = new (TaskTerminalReason Reason, string Text)[]
        {
            (TaskTerminalReason.ToolError, "The tool failed."),
            (TaskTerminalReason.InstanceDead, "The instance running the task stopped responding."),
            (TaskTerminalReason.Drained, "The instance shut down before the task finished."),
            (TaskTerminalReason.Fenced, "The instance running the task lost contact with the database."),
            (TaskTerminalReason.Ttl, "The task passed its time to live."),
            (TaskTerminalReason.InputTimeout, "No answer to an input request arrived in time."),
        };
        var data = new TheoryData<string, string, string?>();
        foreach (var (reason, text) in texts)
        {
            foreach (var stored in new[] { null, string.Empty, "   ", " \t\r\n" })
            {
                data.Add(reason.ToString(), text, stored);
            }
        }

        return data;
    }

    private static FinishedTaskSnapshot Ended(
        TaskTerminalStatus status, TaskTerminalReason reason, string? message)
    {
        var task = TaskReaderHarness.Finished(resultLength: null);
        return task with
        {
            Row = task.Row with { Status = status, TerminalReason = reason, StatusMessage = message },
        };
    }

    private static async Task<string?> MessageReadAsync(TaskReaderHarness harness, Guid taskId) =>
        Assert.IsType<FinishedTaskSnapshot>(await harness.GetAsync(taskId)).Row.StatusMessage;

    [Theory]
    [Trait("Req", "STO-051")]
    [MemberData(nameof(ReasonsWithoutAMessage))]
    public async Task Read_FailedTaskWithoutAMessage_GivesTheTextOfItsReasonAlsoFromTheCache(
        string reason, string text, string? stored)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(
            Ended(TaskTerminalStatus.Failed, Enum.Parse<TaskTerminalReason>(reason), stored));

        var first = await MessageReadAsync(harness, id);
        var second = await MessageReadAsync(harness, id);

        Assert.Equal(text, first);
        Assert.Equal(text, second);
        Assert.Equal(1, harness.DatabaseReads);
    }

    [Theory]
    [Trait("Req", "STO-051")]
    [InlineData("it broke")]
    [InlineData("  padded  ")]
    public async Task Read_FailedTaskWithAMessage_GivesItUnchanged(string stored)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(Ended(TaskTerminalStatus.Failed, TaskTerminalReason.ToolError, stored));

        var first = await MessageReadAsync(harness, id);
        var second = await MessageReadAsync(harness, id);

        Assert.Equal(stored, first);
        Assert.Equal(stored, second);
    }

    [Theory]
    [Trait("Req", "STO-051")]
    [InlineData("Completed", null)]
    [InlineData("Completed", "  ")]
    [InlineData("Cancelled", null)]
    [InlineData("Cancelled", "")]
    public async Task Read_TaskThatIsNotFailed_GivesTheMessageAsStored(string status, string? stored)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(
            Ended(Enum.Parse<TaskTerminalStatus>(status), TaskTerminalReason.None, stored));

        var first = await MessageReadAsync(harness, id);
        var second = await MessageReadAsync(harness, id);

        Assert.Equal(stored, first);
        Assert.Equal(stored, second);
    }

    [Theory]
    [Trait("Req", "STO-051")]
    [InlineData("Queued")]
    [InlineData("Working")]
    [InlineData("InputRequired")]
    public async Task Read_ActiveTaskWithoutAMessage_StaysWithoutOne(string status)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Active(Enum.Parse<ActiveTaskStatus>(status)));

        var task = Assert.IsType<ActiveTaskSnapshot>(await harness.GetAsync(id));

        Assert.Null(task.Row.StatusMessage);
    }
}
