using System.Data;
using System.Data.Common;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>A host stop while a leader step is under way that its cancellation does not interrupt.</summary>
public sealed class HostStopLeaderStepTests
{
    private const int _timeout = 60_000;

    /// <summary>Short, so that a stop that honours it is told from one that does not.</summary>
    private static readonly TimeSpan _controlTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Real time, generous for a loaded machine and still below the default
    /// <c>ControlStatementTimeout</c>. The held step never ends by itself.
    /// </summary>
    private static readonly TimeSpan _stopLimit = TimeSpan.FromSeconds(1.9);

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-048")]
    [InlineData("IsLeader", "database")]
    [InlineData("IsLeader", "other")]
    [InlineData("IsLeader", "cancelled")]
    [InlineData("DeleteDueFinishedTasks", "database")]
    [InlineData("DeleteDueFinishedTasks", "other")]
    [InlineData("DeleteDueFinishedTasks", "cancelled")]
    [InlineData("CountDueFinishedTasks", "database")]
    [InlineData("CountDueFinishedTasks", "other")]
    [InlineData("CountDueFinishedTasks", "cancelled")]
    public async Task HostStop_LeaderStepThatIgnoresItsCancellation_IsNotAwaitedAndEndsOnItsOwn(
        string statement,
        string failure)
    {
        await using var plane = new ControlPlaneHarness(o =>
        {
            o.TerminationGracePeriodSeconds = 0;
            o.ControlStatementTimeout = _controlTimeout;
            o.CleanerInterval = TimeSpan.FromSeconds(10);
        });
        var step = plane.NewPendingTask();
        DbConnection? held = null;
        var armed = false;
        Task? Hold(DbConnection connection)
        {
            if (!Volatile.Read(ref armed))
            {
                return null;
            }

            return Interlocked.CompareExchange(ref held, connection, null) is null ? step.Task : null;
        }

        switch (statement)
        {
            case "IsLeader":
                plane.Control.HoldIsLeader = Hold;
                break;
            case "DeleteDueFinishedTasks":
                plane.Control.HoldDeleteDueFinishedTasks = Hold;
                break;
            default:
                plane.Control.HoldCountDueFinishedTasks = Hold;
                break;
        }

        await plane.StartActiveAsync();
        Volatile.Write(ref armed, true);
        await plane.RunUntilAsync(
            () => Volatile.Read(ref held) is not null, TimeSpan.FromSeconds(40), $"a {statement} call");
        await plane.SettleAsync();

        // The clock does not move: the wait is in real time.
        var stop = plane.StopAsync(TestContext.Current.CancellationToken);
        var first = await Task.WhenAny(stop, Task.Delay(_stopLimit, TestContext.Current.CancellationToken));

        Assert.True(ReferenceEquals(first, stop), $"The host stop still waited after {_stopLimit}.");
        await stop;
        Assert.False(step.Task.IsCompleted);
        Assert.Equal(InstanceDeadReason.Drained, Assert.Single(plane.Control.Marked).Reason);
        var connection = Volatile.Read(ref held)!;
        var calls = plane.Log.Count(Calls.IsLeader) + plane.Log.Count(Calls.DeleteDueFinishedTasks);

        // A failure that escaped the leader's thread would end the test process.
        step.SetException(failure switch
        {
            "database" => new FakeDbException(),
            "cancelled" => new OperationCanceledException(),
            _ => new InvalidOperationException("The step failed after the stop."),
        });
        await plane.WaitForAsync(() => connection.State == ConnectionState.Closed, "the step to end");
        await plane.SettleAsync();

        Assert.Equal(calls, plane.Log.Count(Calls.IsLeader) + plane.Log.Count(Calls.DeleteDueFinishedTasks));
        Assert.Single(plane.Control.Marked);
    }
}
