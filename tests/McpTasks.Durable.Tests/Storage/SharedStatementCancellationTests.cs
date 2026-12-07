using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Storage;

/// <summary>Cancelling the asynchronous shared statements, over a driver that records what it gets.</summary>
public sealed class SharedStatementCancellationTests
{
    private static readonly TimeSpan _realLimit = TimeSpan.FromSeconds(15);

    private static ServiceProvider Services()
    {
        var log = new CallLog(new FakeTimeProvider());
        var services = new ServiceCollection();
        services.AddOptions<DurableTasksOptions>();
        services.AddLogging();
        services.AddSingleton<ITaskStorageProvider>(new FakeStorageProvider(log));
        services.AddSingleton<IMcpTasksMetrics>(new FakeMetrics(log));
        services.AddMcpTasksStorage();
        return services.BuildServiceProvider();
    }

    private static Task CallAsync(
        IServiceProvider services,
        string statement,
        RecordingDbConnection connection,
        CancellationToken token)
    {
        var tasks = services.GetRequiredService<ITaskStatements>();
        var control = services.GetRequiredService<IControlStatements>();
        var id = Guid.NewGuid();
        return statement switch
        {
            "CountQueuedTasks" => tasks.CountQueuedTasksAsync(connection, "issuer", "subject", token),
            "ReadOutstandingInputRequests" =>
                tasks.ReadOutstandingInputRequestsAsync(connection, id, "issuer", "subject", token),
            "InsertInputRequest" => tasks.InsertInputRequestAsync(
                connection, id, Guid.NewGuid(), Guid.NewGuid(), new byte[] { 1 }, "waiting", token),
            "UpdateStatus" => tasks.UpdateStatusAsync(
                connection, id, Guid.NewGuid(), ActiveTaskStatus.Working, "busy", token),
            "ReadAnswer" => tasks.ReadAnswerAsync(connection, id, token),
            "ReadEndedTask" => tasks.ReadEndedTaskAsync(connection, id, token),
            "IsLeader" => control.IsLeaderAsync(connection, id, token),
            "DeleteDueFinishedTasks" => control.DeleteDueFinishedTasksAsync(connection, 10, token),
            "CountDueFinishedTasks" => control.CountDueFinishedTasksAsync(connection, token),
            _ => throw new ArgumentOutOfRangeException(nameof(statement)),
        };
    }

    [Theory]
    [Trait("Req", "STO-049")]
    [InlineData("CountQueuedTasks")]
    [InlineData("ReadOutstandingInputRequests")]
    [InlineData("InsertInputRequest")]
    [InlineData("UpdateStatus")]
    [InlineData("ReadAnswer")]
    [InlineData("ReadEndedTask")]
    [InlineData("IsLeader")]
    [InlineData("DeleteDueFinishedTasks")]
    [InlineData("CountDueFinishedTasks")]
    public async Task SharedStatement_AlreadyCancelled_ThrowsWithoutARoundTrip(string statement)
    {
        await using var services = Services();
        await using var connection = new RecordingDbConnection();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CallAsync(services, statement, connection, cancel.Token));

        Assert.Empty(connection.RoundTrips);
    }

    [Theory]
    [Trait("Req", "STO-049")]
    [InlineData("CountQueuedTasks")]
    [InlineData("ReadOutstandingInputRequests")]
    [InlineData("UpdateStatus")]
    [InlineData("ReadAnswer")]
    [InlineData("ReadEndedTask")]
    [InlineData("IsLeader")]
    [InlineData("DeleteDueFinishedTasks")]
    [InlineData("CountDueFinishedTasks")]
    public async Task SharedStatement_CancelledDuringARoundTrip_IsNotInterruptedAndFailsAsTheDriverDoes(
        string statement)
    {
        await using var services = Services();
        await using var connection = new RecordingDbConnection();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roundTrip = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Hold = (_, kind) =>
        {
            if (kind != RoundTripKind.Execute)
            {
                return null;
            }

            entered.TrySetResult();
            return roundTrip.Task;
        };
        using var cancel = new CancellationTokenSource();
        var call = Task.Run(
            () => CallAsync(services, statement, connection, cancel.Token), TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(_realLimit, TestContext.Current.CancellationToken);

        await cancel.CancelAsync();
        // An interrupting call would end at once; a correct one cannot end before the round trip does.
        var first = await Task.WhenAny(call, Task.Delay(100, TestContext.Current.CancellationToken));
        var interrupted = ReferenceEquals(first, call);
        var handedCancelled = connection.Tokens.Any(t => t.IsCancellationRequested);
        roundTrip.SetException(new FakeDbException("The connection's limit."));
        var failure = await Record.ExceptionAsync(
            () => call.WaitAsync(_realLimit, TestContext.Current.CancellationToken));

        Assert.False(interrupted);
        Assert.False(handedCancelled);
        Assert.Equal(0, connection.CommandCancels);
        Assert.IsType<FakeDbException>(failure);
    }

    [Fact]
    [Trait("Req", "STO-049")]
    [Trait("Req", "STO-018")]
    public async Task InsertInputRequest_CancelledDuringARoundTripBeforeTheCommit_SendsNothingFurtherAndRollsBack()
    {
        await using var services = Services();
        var cancelledAt = 0;
        while (true)
        {
            await using var connection = new RecordingDbConnection();
            var entered = new TaskCompletionSource<RoundTripKind>(TaskCreationOptions.RunContinuationsAsynchronously);
            var roundTrip = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = cancelledAt;
            connection.Hold = (number, kind) =>
            {
                if (number != held)
                {
                    return null;
                }

                entered.TrySetResult(kind);
                return roundTrip.Task;
            };
            using var cancel = new CancellationTokenSource();
            var call = Task.Run(
                () => CallAsync(services, "InsertInputRequest", connection, cancel.Token),
                TestContext.Current.CancellationToken);
            var kind = await entered.Task.WaitAsync(_realLimit, TestContext.Current.CancellationToken);
            if (kind == RoundTripKind.Commit)
            {
                roundTrip.SetResult();
                await call.WaitAsync(_realLimit, TestContext.Current.CancellationToken);
                break;
            }

            await cancel.CancelAsync();
            var first = await Task.WhenAny(call, Task.Delay(100, TestContext.Current.CancellationToken));
            var interrupted = ReferenceEquals(first, call);
            var handedCancelled = connection.Tokens.Any(t => t.IsCancellationRequested);
            roundTrip.SetResult();
            var failure = await Record.ExceptionAsync(
                () => call.WaitAsync(_realLimit, TestContext.Current.CancellationToken));

            Assert.False(interrupted, $"Round trip {cancelledAt} ({kind}) was interrupted.");
            Assert.False(handedCancelled);
            Assert.Equal(0, connection.CommandCancels);
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
            Assert.Equal(cancelledAt + 1, connection.RoundTrips.Count);
            Assert.DoesNotContain(RoundTripKind.Commit, connection.RoundTrips);
            Assert.True(
                connection.TransactionRolledBack || connection.TransactionDisposed,
                $"The transaction stayed open after a cancellation during round trip {cancelledAt}.");
            cancelledAt++;
        }

        // The begin and at least one statement lie before the commit.
        Assert.True(cancelledAt >= 2, $"Only {cancelledAt} round trips before the commit.");
    }

    [Fact]
    [Trait("Req", "STO-049")]
    [Trait("Req", "STO-018")]
    public async Task InsertInputRequest_CancelledDuringTheCommit_IsNotInterruptedAndSucceeds()
    {
        await using var services = Services();
        await using var connection = new RecordingDbConnection();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Hold = (_, kind) =>
        {
            if (kind != RoundTripKind.Commit)
            {
                return null;
            }

            entered.TrySetResult();
            return commit.Task;
        };
        using var cancel = new CancellationTokenSource();
        var statements = services.GetRequiredService<ITaskStatements>();
        var call = Task.Run(
            () => statements.InsertInputRequestAsync(
                connection, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new byte[] { 1 }, "waiting", cancel.Token),
            TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(_realLimit, TestContext.Current.CancellationToken);

        await cancel.CancelAsync();
        var first = await Task.WhenAny(call, Task.Delay(100, TestContext.Current.CancellationToken));
        var interrupted = ReferenceEquals(first, call);
        var handedCancelled = connection.Tokens.Any(t => t.IsCancellationRequested);
        commit.SetResult();
        var inserted = await call.WaitAsync(_realLimit, TestContext.Current.CancellationToken);

        Assert.False(interrupted);
        Assert.False(handedCancelled);
        Assert.Equal(0, connection.CommandCancels);
        Assert.True(inserted);
        Assert.False(connection.TransactionRolledBack);
    }
}
