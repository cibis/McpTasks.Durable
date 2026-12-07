using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Storage;

public sealed class TaskReaderTests
{
    [Fact]
    [Trait("Req", "STO-024")]
    public async Task Read_InputRequiredTask_ReturnsEveryUnansweredRequest()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Active(ActiveTaskStatus.InputRequired));
        OutstandingInputRequest[] requests =
        [
            new(Guid.NewGuid(), "first"u8.ToArray()),
            new(Guid.NewGuid(), "second"u8.ToArray()),
        ];
        harness.Statements.OnReadOutstandingInputRequests = _ => requests;

        var task = Assert.IsType<ActiveTaskSnapshot>(await harness.GetAsync(id));

        Assert.Equal(requests, task.InputRequests);
    }

    [Fact]
    [Trait("Req", "STO-024")]
    public async Task Read_InputRequiredTask_ReadsTheRequestsOwnerFilteredAfterTheDialectRead()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Active(ActiveTaskStatus.InputRequired));

        await harness.GetAsync(id);

        var calls = harness.Log.Of(Calls.Read, Calls.ReadOutstandingInputRequests);
        Assert.Equal([Calls.Read, Calls.ReadOutstandingInputRequests], calls.Select(c => c.Name));
        var statement = calls[1];
        Assert.Equal(ConnectionPlane.Data, statement.Argument<FakeDbConnection>(0).Plane);
        Assert.Equal(id, statement.Argument<Guid>(1));
        Assert.Equal(TaskReaderHarness.Issuer, statement.Argument<string>(2));
        Assert.Equal(TaskReaderHarness.Subject, statement.Argument<string>(3));
    }

    [Fact]
    [Trait("Req", "STO-024")]
    public async Task Read_EveryRequestAnsweredMeanwhile_ReturnsTheTaskWithAnEmptyList()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Active(ActiveTaskStatus.InputRequired));

        var task = Assert.IsType<ActiveTaskSnapshot>(await harness.GetAsync(id));

        Assert.Equal(ActiveTaskStatus.InputRequired, task.Row.Status);
        Assert.Empty(task.InputRequests);
    }

    [Theory]
    [Trait("Req", "STO-024")]
    [InlineData(nameof(ActiveTaskStatus.Queued))]
    [InlineData(nameof(ActiveTaskStatus.Working))]
    public async Task Read_TaskNotWaitingForInput_HasNoInputRequests(string status)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Active(Enum.Parse<ActiveTaskStatus>(status)));
        harness.Statements.OnReadOutstandingInputRequests =
            _ => [new OutstandingInputRequest(Guid.NewGuid(), "stale"u8.ToArray())];

        var task = Assert.IsType<ActiveTaskSnapshot>(await harness.GetAsync(id));

        Assert.Empty(task.InputRequests);
    }

    [Fact]
    [Trait("Req", "STO-025")]
    [Trait("Req", "STO-021")]
    public async Task Read_FinishedTaskFromTheCache_GivesTheSameTimesAsTheFirstRead()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished());
        var first = await harness.GetAsync(id);
        harness.Time.Advance(TimeSpan.FromMinutes(5));

        var second = await harness.GetAsync(id);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first.CreatedAt, second.CreatedAt);
        Assert.Equal(first.LastUpdatedAt, second.LastUpdatedAt);
        Assert.Equal(first.Ttl, second.Ttl);
    }
}
