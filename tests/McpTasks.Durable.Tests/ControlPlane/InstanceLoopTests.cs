using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

public sealed class InstanceLoopTests
{
    private const int _timeout = 60_000;

    /// <summary>A step small against the 500 ms tick, for measuring claim spacing.</summary>
    private static readonly TimeSpan _fine = TimeSpan.FromMilliseconds(100);

    private static ClaimResult OneTask() =>
        new(true, [new ClaimedTask(Guid.NewGuid(), new byte[] { 1 }, "echo", "1")]);

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-021")]
    public async Task Reconcile_EntryCreatedBeforeThePollAndAbsent_IsCancelled()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        var gone = Guid.NewGuid();
        plane.Registry.Add(gone);

        await plane.RunUntilMoreAsync(Calls.Poll, 2);

        Assert.Contains(gone, plane.Registry.Cancelled);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-021")]
    public async Task Reconcile_EntryWhoseTaskIsInTheResult_IsKept()
    {
        await using var plane = new ControlPlaneHarness();
        var plain = Guid.NewGuid();
        var answered = Guid.NewGuid();
        var gone = Guid.NewGuid();
        plane.Provider.OnPoll = _ =>
        [
            new InstancePollRow(plain, null),
            new InstancePollRow(answered, Guid.NewGuid()),
            new InstancePollRow(answered, Guid.NewGuid()),
        ];
        await plane.StartActiveAsync();
        plane.Registry.Add(plain);
        plane.Registry.Add(answered);
        plane.Registry.Add(gone);

        await plane.RunUntilMoreAsync(Calls.Poll, 5);

        Assert.All(plane.Registry.Cancelled, id => Assert.Equal(gone, id));
        Assert.NotEmpty(plane.Registry.Cancelled);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-021")]
    public async Task Reconcile_EntryCreatedWhileThePollRan_IsNotCancelledByThatPoll()
    {
        await using var plane = new ControlPlaneHarness();
        var late = Guid.NewGuid();
        var polls = 0;
        var arm = false;
        int? cancelledBeforeNextPoll = null;
        plane.Provider.OnPoll = _ =>
        {
            if (Volatile.Read(ref arm))
            {
                switch (Interlocked.Increment(ref polls))
                {
                    case 1:
                        // The poll takes a moment, and the task starts while it runs: the result
                        // does not know it.
                        plane.Time.Advance(TimeSpan.FromMilliseconds(10));
                        plane.Registry.Add(late);
                        return [];
                    case 2:
                        cancelledBeforeNextPoll = plane.Registry.Cancelled.Count;
                        break;
                    default:
                        break;
                }

                return [new InstancePollRow(late, null)];
            }

            return [];
        };
        await plane.StartActiveAsync();
        Volatile.Write(ref arm, true);

        await plane.RunUntilAsync(() => Volatile.Read(ref polls) >= 3, TimeSpan.FromSeconds(10), "three polls");

        Assert.Equal(0, cancelledBeforeNextPoll);
        Assert.Empty(plane.Registry.Cancelled);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-021")]
    public async Task Reconcile_PollFails_CancelsNothing()
    {
        await using var plane = new ControlPlaneHarness();
        await plane.StartActiveAsync();
        plane.Provider.OnPoll = _ => throw new FakeDbException();
        await plane.RunUntilMoreAsync(Calls.Poll, 1);
        var before = plane.Registry.Cancelled.Count;
        plane.Registry.Add(Guid.NewGuid());

        await plane.RunUntilMoreAsync(Calls.Poll, 5);

        Assert.Equal(before, plane.Registry.Cancelled.Count);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-022")]
    public async Task Poll_PendingAnswers_AreAllHandedToExecutionBeforeAnyClaim()
    {
        await using var plane = new ControlPlaneHarness();
        var first = (Task: Guid.NewGuid(), Request: Guid.NewGuid());
        var second = (Task: first.Task, Request: Guid.NewGuid());
        var third = (Task: Guid.NewGuid(), Request: Guid.NewGuid());
        plane.Provider.OnPoll = _ =>
        [
            new InstancePollRow(first.Task, first.Request),
            new InstancePollRow(second.Task, second.Request),
            new InstancePollRow(Guid.NewGuid(), null),
            new InstancePollRow(third.Task, third.Request),
        ];
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Claim, 1);

        var claim = plane.Log.Of(Calls.Claim)[0];
        var handedOver = plane.Log.Of(Calls.TryDeliverAnswer)
            .Where(c => c.Sequence < claim.Sequence)
            .Select(c => (c.Argument<Guid>(0), c.Argument<Guid>(1)))
            .Distinct()
            .ToHashSet();
        Assert.True(handedOver.SetEquals([first, second, third]), $"Handed over {handedOver.Count} answers.");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-022")]
    public async Task Poll_RowWithoutPendingAnswer_HandsNothingToExecution()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnPoll = _ => [new InstancePollRow(Guid.NewGuid(), null)];
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Poll, 4);

        Assert.Empty(plane.Log.Of(Calls.TryDeliverAnswer));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-022")]
    [Trait("Req", "CTL-023")]
    public async Task Poll_AnswerLeftWaitingForASlot_IsNotFollowedByAClaim()
    {
        await using var plane = new ControlPlaneHarness();
        var row = new InstancePollRow(Guid.NewGuid(), Guid.NewGuid());
        plane.Provider.OnPoll = _ => [row];
        plane.Executor.OnTryDeliverAnswer = (_, _) =>
        {
            plane.Slots.AnswersWaitingForSlot = 1;
            return false;
        };
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Poll, 5);

        Assert.NotEmpty(plane.Log.Of(Calls.TryDeliverAnswer));
        Assert.Empty(plane.Log.Of(Calls.Claim));
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-023")]
    [InlineData(3, 0, 0)]
    [InlineData(4, 0, 0)]
    [InlineData(0, 2, 0)]
    [InlineData(0, 3, 0)]
    [InlineData(0, 0, 1)]
    public async Task Claim_GateClosed_ClaimsNothingUntilItOpens(int running, int waiting, int answers)
    {
        await using var plane = new ControlPlaneHarness(o =>
        {
            o.MaxConcurrentTasks = 3;
            o.MaxWaitingTasks = 2;
        });
        plane.Slots.RunningCount = running;
        plane.Slots.WaitingCount = waiting;
        plane.Slots.AnswersWaitingForSlot = answers;
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(plane.Log.Of(Calls.Poll));
        Assert.Empty(plane.Log.Of(Calls.Claim));

        plane.Slots.RunningCount = 0;
        plane.Slots.WaitingCount = 0;
        plane.Slots.AnswersWaitingForSlot = 0;
        await plane.RunUntilMoreAsync(Calls.Claim, 1, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-023")]
    public async Task Claim_OneBelowBothLimits_Claims()
    {
        await using var plane = new ControlPlaneHarness(o =>
        {
            o.MaxConcurrentTasks = 3;
            o.MaxWaitingTasks = 2;
        });
        plane.Slots.RunningCount = 2;
        plane.Slots.WaitingCount = 1;
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Claim, 1, TimeSpan.FromSeconds(5));

        Assert.Equal(1, plane.Log.Of(Calls.Claim)[0].Argument<int>(3));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-023")]
    public async Task Claim_WhileDraining_ClaimsNothing()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnClaim = _ => OneTask();
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Claim, 2);

        plane.Drain.BeginDrain();
        await plane.SettleAsync();
        var claims = plane.Log.Count(Calls.Claim);
        var polls = plane.Log.Count(Calls.Poll);
        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.True(plane.Log.Count(Calls.Poll) > polls, "The loop stopped, so the gate was not exercised.");
        Assert.Equal(claims, plane.Log.Count(Calls.Claim));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-023")]
    public async Task Claim_WhileFenced_ClaimsNothing()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnClaim = _ => OneTask();
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Claim, 2);
        plane.Control.OnRegister = _ => throw new FakeDbException();
        plane.Control.OnMarkDead = (_, _) => throw new FakeDbException();
        plane.Provider.OnHeartbeat = _ => 0;
        await plane.RunUntilAsync(() => plane.State.IsFenced, TimeSpan.FromSeconds(10), "the fence");
        await plane.SettleAsync();
        var claims = plane.Log.Count(Calls.Claim);

        await plane.RunForAsync(TimeSpan.FromSeconds(10));

        Assert.True(plane.State.IsFenced);
        Assert.Equal(claims, plane.Log.Count(Calls.Claim));
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-024")]
    [InlineData(50, 0, 16, 16)] // the default batch
    [InlineData(50, 47, 16, 3)] // the free slots
    [InlineData(5, 0, 16, 5)] // the free slots
    [InlineData(50, 0, 4, 4)] // the configured batch
    [InlineData(50, 0, 100, 16)] // never above 16
    public async Task Claim_BatchSize_IsAtMostFreeSlotsSixteenAndTheOption(
        int maxRunning,
        int running,
        int batchSize,
        int limit)
    {
        await using var plane = new ControlPlaneHarness(o =>
        {
            o.MaxConcurrentTasks = maxRunning;
            o.ClaimBatchSize = batchSize;
        });
        plane.Slots.RunningCount = running;
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Claim, 2);

        Assert.All(plane.Log.Of(Calls.Claim), c => Assert.InRange(c.Argument<int>(3), 1, limit));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-024")]
    public async Task Claim_ToolFilter_IsTheCatalogOfThisInstance()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Catalog.ToolNames = ["alpha", "beta"];
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Claim, 1);

        var tools = plane.Log.Of(Calls.Claim)[0].Argument<string[]>(2);
        Assert.Equal(["alpha", "beta"], tools.Order(StringComparer.Ordinal));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-024")]
    public async Task Claim_NoTools_ClaimsNothingUntilThereAreSome()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Catalog.ToolNames = [];
        await plane.StartActiveAsync();

        await plane.RunForAsync(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(plane.Log.Of(Calls.Poll));
        Assert.Empty(plane.Log.Of(Calls.Claim));

        plane.Catalog.ToolNames = ["echo"];
        await plane.RunUntilMoreAsync(Calls.Claim, 1, TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-024")]
    public async Task Claim_WhileTheLastClaimReturnedRows_HappensEveryTick()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnClaim = _ => OneTask();
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Claim, 1);
        var polls = plane.Log.Count(Calls.Poll);
        var claims = plane.Log.Count(Calls.Claim);

        await plane.RunForAsync(TimeSpan.FromSeconds(10), _fine);

        var newPolls = plane.Log.Count(Calls.Poll) - polls;
        var newClaims = plane.Log.Count(Calls.Claim) - claims;
        // 500 ms +- 20 % gives 16 to 25 ticks in 10 s.
        Assert.InRange(newPolls, 15, 26);
        Assert.InRange(newClaims, newPolls - 1, newPolls + 1);
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-024")]
    [InlineData(1)] // the default
    [InlineData(4)]
    public async Task Claim_WhileTheLastClaimFoundNothing_HappensOncePerIdleInterval(int seconds)
    {
        var idle = TimeSpan.FromSeconds(seconds);
        await using var plane = new ControlPlaneHarness(o => o.IdleClaimInterval = idle);

        // The instance owns a task, so it is not idle and its ticks stay short (CTL-069).
        var owned = Guid.NewGuid();
        plane.Registry.Add(owned);
        plane.Provider.OnPoll = _ => [new InstancePollRow(owned, null)];
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Claim, 1);

        await plane.RunForAsync(idle * 12, _fine);

        var claims = plane.Log.Of(Calls.Claim);
        var gaps = claims.Zip(claims.Skip(1), (a, b) => plane.Between(a.At, b.At)).ToList();
        Assert.True(gaps.Count >= 6, $"Only {gaps.Count + 1} claims in twelve idle intervals.");
        // Never as often as a tick, never later than the interval plus one longest tick.
        Assert.All(
            gaps,
            gap => Assert.InRange(
                gap,
                idle - TimeSpan.FromMilliseconds(300),
                idle + TimeSpan.FromMilliseconds(800)));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-024")]
    public async Task Claim_AfterAnEmptyClaimFollowingRows_SlowsDownAgain()
    {
        await using var plane = new ControlPlaneHarness();
        plane.Provider.OnClaim = _ => OneTask();
        await plane.StartActiveAsync();
        await plane.RunUntilMoreAsync(Calls.Claim, 4);

        plane.Provider.OnClaim = _ => new ClaimResult(true, []);
        await plane.RunUntilMoreAsync(Calls.Claim, 1);
        var empty = plane.Log.Of(Calls.Claim)[^1];
        await plane.RunUntilMoreAsync(Calls.Claim, 1);
        var next = plane.Log.Of(Calls.Claim)[^1];

        Assert.True(
            plane.Between(empty.At, next.At) >= TimeSpan.FromMilliseconds(700),
            $"The next claim came after {plane.Between(empty.At, next.At)}.");
    }
}
