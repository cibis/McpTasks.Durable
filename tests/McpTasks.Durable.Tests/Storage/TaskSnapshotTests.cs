using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Storage;

public sealed class TaskSnapshotTests
{
    private static readonly DateTimeOffset _created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Req", "STO-025")]
    public void QueuedTask_Times_AreCreationCreationAndExpiryMinusCreation()
    {
        var queued = TaskReaderHarness.Active(ActiveTaskStatus.Queued);
        var task = new ActiveTaskSnapshot(queued.Row with
        {
            CreatedAt = _created,
            QueuedAt = _created.AddSeconds(1),
            ClaimedAt = null,
            ExpiresAt = _created.AddHours(7),
        });

        Assert.Equal(_created, task.CreatedAt);
        Assert.Equal(_created, task.LastUpdatedAt);
        Assert.Equal(TimeSpan.FromHours(7), task.Ttl);
    }

    [Theory]
    [Trait("Req", "STO-025")]
    [InlineData(nameof(ActiveTaskStatus.Working))]
    [InlineData(nameof(ActiveTaskStatus.InputRequired))]
    public void ClaimedTask_LastUpdated_IsTheClaimTime(string status)
    {
        var claimed = TaskReaderHarness.Active(Enum.Parse<ActiveTaskStatus>(status));
        var task = new ActiveTaskSnapshot(claimed.Row with
        {
            CreatedAt = _created,
            ClaimedAt = _created.AddMinutes(2),
            ExpiresAt = _created.AddHours(7),
            StatusMessage = "updated later",
        });

        Assert.Equal(_created, task.CreatedAt);
        Assert.Equal(_created.AddMinutes(2), task.LastUpdatedAt);
        Assert.Equal(TimeSpan.FromHours(7), task.Ttl);
    }

    [Fact]
    [Trait("Req", "STO-025")]
    public void FinishedTask_Times_AreCreationEndAndResultExpiryMinusCreation()
    {
        var finished = TaskReaderHarness.Finished();
        var task = new FinishedTaskSnapshot(finished.Row with
        {
            CreatedAt = _created,
            EndedAt = _created.AddMinutes(3),
            ResultExpiresAt = _created.AddHours(7),
            DeleteAfter = _created.AddDays(9),
        });

        Assert.Equal(_created, task.CreatedAt);
        Assert.Equal(_created.AddMinutes(3), task.LastUpdatedAt);
        Assert.Equal(TimeSpan.FromHours(7), task.Ttl);
    }
}
