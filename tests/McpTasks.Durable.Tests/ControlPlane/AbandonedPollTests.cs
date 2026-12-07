using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

// Every wait of ControlPlaneHarness observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.ControlPlane;

/// <summary>The polled tasks the instance does not run, handed to Execution as abandoned.</summary>
public sealed class AbandonedPollTests
{
    private const int _timeout = 60_000;

    private static IReadOnlyList<(Guid TaskId, Guid InstanceId)> Failed(ControlPlaneHarness plane) =>
        [.. plane.Log.Of(Calls.TryFailAbandoned).Select(c => (c.Argument<Guid>(0), c.Argument<Guid>(1)))];

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-050")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Poll_TaskWithoutAnEntry_IsHandedOverOncePerPollForAsLongAsItShows(bool accepted)
    {
        await using var plane = new ControlPlaneHarness();
        plane.Executor.OnTryFailAbandoned = (_, _) => accepted;
        var abandoned = Guid.NewGuid();
        var running = Guid.NewGuid();
        plane.Provider.OnPoll = _ =>
        [
            new InstancePollRow(abandoned, Guid.NewGuid()),
            new InstancePollRow(abandoned, Guid.NewGuid()),
            new InstancePollRow(running, null),
            new InstancePollRow(abandoned, Guid.NewGuid()),
        ];
        plane.Registry.Add(running);
        await plane.StartActiveAsync();

        await plane.RunUntilMoreAsync(Calls.Poll, 5);
        await plane.SettleAsync();

        var polls = plane.Log.Of(Calls.Poll);
        var handed = plane.Log.Of(Calls.TryFailAbandoned);
        Assert.All(
            Failed(plane),
            call => Assert.Equal((abandoned, plane.State.InstanceId), call));
        for (var i = 0; i < polls.Count - 1; i++)
        {
            Assert.Single(
                handed,
                call => call.Sequence > polls[i].Sequence && call.Sequence < polls[i + 1].Sequence);
        }
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-050")]
    public async Task Poll_EntryRemovedWhileThePollRan_IsNotHandedOverByThatPoll()
    {
        await using var plane = new ControlPlaneHarness();
        var finishing = Guid.NewGuid();
        var arm = false;
        var polls = 0;
        int? beforeTheNextPoll = null;
        plane.Provider.OnPoll = _ =>
        {
            if (!Volatile.Read(ref arm))
            {
                return [];
            }

            switch (Interlocked.Increment(ref polls))
            {
                case 1:
                    // The task ends while the poll runs; the result still shows it.
                    plane.Time.Advance(TimeSpan.FromMilliseconds(10));
                    plane.Registry.Remove(finishing);
                    return [new InstancePollRow(finishing, null)];
                case 2:
                    beforeTheNextPoll = Failed(plane).Count;
                    return [];
                default:
                    return [];
            }
        };
        await plane.StartActiveAsync();
        plane.Registry.Add(finishing);
        await plane.AdvanceAsync(ControlPlaneHarness.Step);
        Volatile.Write(ref arm, true);

        await plane.RunUntilAsync(() => Volatile.Read(ref polls) >= 3, TimeSpan.FromSeconds(10), "three polls");

        Assert.Equal(0, beforeTheNextPoll);
        Assert.Empty(Failed(plane));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-050")]
    public async Task Poll_EntryThatAppearsOnlyDuringThePoll_IsHandedOver()
    {
        await using var plane = new ControlPlaneHarness();
        var late = Guid.NewGuid();
        var arm = false;
        var polls = 0;
        int? beforeTheNextPoll = null;
        plane.Provider.OnPoll = _ =>
        {
            if (!Volatile.Read(ref arm))
            {
                return [];
            }

            switch (Interlocked.Increment(ref polls))
            {
                case 1:
                    plane.Time.Advance(TimeSpan.FromMilliseconds(10));
                    plane.Registry.Add(late);
                    return [new InstancePollRow(late, null)];
                case 2:
                    beforeTheNextPoll = Failed(plane).Count;
                    break;
                default:
                    break;
            }

            return [new InstancePollRow(late, null)];
        };
        await plane.StartActiveAsync();
        Volatile.Write(ref arm, true);

        await plane.RunUntilAsync(() => Volatile.Read(ref polls) >= 4, TimeSpan.FromSeconds(10), "four polls");

        // The snapshot is the one before the poll: handed over by the first, not by later ones.
        Assert.Equal(1, beforeTheNextPoll);
        Assert.Equal([(late, plane.State.InstanceId)], Failed(plane));
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "CTL-050")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Poll_RegistrationEndedWhileItRan_HandsNothingOver(bool registeredAnew)
    {
        await using var plane = new ControlPlaneHarness();
        var gate = plane.NewGate();
        var arm = false;
        var armed = 1;
        var entered = 0;
        var task = Guid.NewGuid();
        plane.Provider.OnPoll = _ =>
        {
            if (!Volatile.Read(ref arm) || Interlocked.Exchange(ref armed, 0) != 1)
            {
                return [];
            }

            Volatile.Write(ref entered, 1);
            gate.Wait();
            return [new InstancePollRow(task, null)];
        };
        await plane.StartActiveAsync();
        var polled = plane.State.InstanceId;
        Volatile.Write(ref arm, true);
        await plane.RunUntilAsync(() => Volatile.Read(ref entered) == 1, TimeSpan.FromSeconds(10), "the poll");
        if (!registeredAnew)
        {
            plane.Control.OnRegister = _ => throw new FakeDbException();
        }

        var fenceOnce = 1;
        plane.Provider.OnHeartbeat = _ => Interlocked.Exchange(ref fenceOnce, 0) == 1 ? 0 : 1;
        await plane.RunUntilAsync(
            () => registeredAnew
                ? plane.State.InstanceId != polled && plane.State.IsActive
                : plane.State.IsFenced,
            TimeSpan.FromSeconds(30),
            "the end of the registration");

        gate.Release();
        await plane.RunForAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(Failed(plane));
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "CTL-050")]
    public async Task Poll_ThatFails_HandsNothingOver()
    {
        await using var plane = new ControlPlaneHarness();
        var arm = false;
        var polls = 0;
        var task = Guid.NewGuid();
        plane.Provider.OnPoll = _ =>
        {
            if (!Volatile.Read(ref arm))
            {
                return [];
            }

            return Interlocked.Increment(ref polls) == 1
                ? [new InstancePollRow(task, null)]
                : throw new FakeDbException();
        };
        await plane.StartActiveAsync();
        Volatile.Write(ref arm, true);

        await plane.RunUntilAsync(() => Volatile.Read(ref polls) >= 5, TimeSpan.FromSeconds(30), "failed polls");
        await plane.SettleAsync();

        // Only the successful poll; its result is not used again.
        Assert.Equal([(task, plane.State.InstanceId)], Failed(plane));
    }
}
