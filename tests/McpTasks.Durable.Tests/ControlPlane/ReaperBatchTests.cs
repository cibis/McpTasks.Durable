using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>The reaper ceiling of operations 11 and 12, which is the caller's.</summary>
public sealed class ReaperBatchTests
{
    private const int _timeout = 60_000;
    private const int _ceiling = 500;

    [Theory(Timeout = _timeout)]
    [Trait("Req", "STO-034")]
    [InlineData(Calls.Sweep)]
    [InlineData(Calls.Expire)]
    public async Task ReaperRequest_AlsoAfterAFullBatch_AsksForAtMostFiveHundred(string statement)
    {
        await using var plane = new ControlPlaneHarness();
        var sweeps = 0;
        var expiries = 0;
        // The first batch of each statement is full, so that a repeat is asked for as well.
        plane.Provider.OnSweep = request => Interlocked.Increment(ref sweeps) == 1
            ? Reaped.Sweep(request.BatchSize, 0, 0)
            : new SweepResult([]);
        plane.Provider.OnExpire = request => Interlocked.Increment(ref expiries) == 1
            ? Reaped.Many(TaskTerminalReason.Ttl, request.BatchSize)
            : [];
        await plane.StartActiveAsync();

        // The full batch, its repeat and a later run.
        await plane.RunUntilAsync(
            () => plane.Log.Count(statement) >= 3, TimeSpan.FromSeconds(60), $"three calls of {statement}");

        Assert.All(
            plane.Log.Of(statement),
            call => Assert.InRange(call.Argument<ReaperMoveRequest>(1).BatchSize, 1, _ceiling));
    }
}
