using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>
/// The token and Origin rules, the anonymous paths and readiness (REF-017 to REF-020, REF-025, CTL-070) on instance 1
/// of two instances in broker mode: the same checks as polling mode, through the shared base class.
/// </summary>
[Collection(BrokerGroup.Name)]
[Trait("Category", "AuthSample")]
[BrokerMode]
public sealed class AuthenticationBrokerTests(BrokerHost broker) : AuthenticationTestsBase(broker.Instance(0));

/// <summary>Owner isolation (REF-021 to REF-023) on instance 1 in broker mode, the same checks as polling mode.</summary>
[Collection(BrokerGroup.Name)]
[Trait("Category", "AuthSample")]
[BrokerMode]
public sealed class OwnerIsolationBrokerTests(BrokerHost broker) : OwnerIsolationTestsBase(broker.Instance(0));

/// <summary>
/// Two instances sharing one database and one broker: a task created through one instance is reached through the
/// other only by its owner, and cancellation reaches the instance that runs the task through the broker's
/// signal (HST-045, HST-046, CTL-052 to CTL-055, CTL-070). Not every task runs where it was created, which is
/// the point: what the caller sees must not depend on it.
/// </summary>
[Collection(BrokerGroup.Name)]
[Trait("Category", "AuthSample")]
[BrokerMode]
public sealed class BrokerTwoInstanceTests(BrokerHost broker) : IDisposable
{
    private static readonly string[] ActiveStatuses = ["queued", "working"];

    private readonly McpHttp _first = new(broker.Instance(0).BaseUri);
    private readonly McpHttp _second = new(broker.Instance(1).BaseUri);

    public void Dispose()
    {
        _first.Dispose();
        _second.Dispose();
    }

    private string Token(string user) => broker.Host.Issuer.For(user);

    private static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    [Fact]
    [Trait("Req", "CTL-070")]
    [Trait("Req", "HST-046")]
    public async Task Ready_BothInstancesInBrokerMode_AnswerReady()
    {
        foreach (var instance in new[] { _first, _second })
        {
            var reply = await instance.GetPathAsync("/health/ready");

            Assert.Equal(200, reply.Status);
        }
    }

    [Fact]
    [Trait("Req", "REF-040")]
    [Trait("Req", "HST-046")]
    [Trait("Req", "CTL-053")]
    public async Task InMemoryBroker_IsTheOneBroker_BothInstancesSubscribeAndWorkIsAnnounced()
    {
        if (BrokerCluster.IsReal)
        {
            Assert.Skip("The in-memory broker is not used with the real Service Bus (Broker=Real).");
        }

        var memory = broker.Cluster.Broker!;
        var alice = Token(NewUser("alice"));
        var id = (await _first.SleepAsync(1, alice)).TaskId!;

        await _first.WaitForStatusAsync(id, alice, TimeSpan.FromSeconds(121), "completed", "failed", "cancelled");

        Assert.True(memory.Subscribed.Distinct().Count() >= 2, "Both instances subscribe to their signals (CTL-053).");
        Assert.NotEmpty(memory.Announced);
    }

    [Fact]
    [Trait("Req", "REF-021")]
    [Trait("Req", "REF-022")]
    public async Task TaskOfAlice_ReadByAliceOnEitherInstance_AndNotFoundForBobOnBoth()
    {
        var alice = Token(NewUser("alice"));
        var bob = Token(NewUser("bob"));
        var id = (await _first.SleepAsync(60, alice)).TaskId!;

        try
        {
            Assert.NotNull((await _first.GetAsync(id, alice)).TaskStatus);
            Assert.NotNull((await _second.GetAsync(id, alice)).TaskStatus);

            var unknown = Guid.NewGuid().ToString("N");
            foreach (var instance in new[] { _first, _second })
            {
                var other = await instance.GetAsync(id, bob);
                var none = await instance.GetAsync(unknown, bob);
                Assert.Equal(-32602, other.ErrorCode);
                Assert.Equal(none.Status, other.Status);
                Assert.Equal(none.ErrorMessage!.Replace(unknown, "<id>"), other.ErrorMessage!.Replace(id, "<id>"));
            }
        }
        finally
        {
            await _first.CancelAsync(id, alice);
        }
    }

    [Fact]
    [Trait("Req", "REF-022")]
    [Trait("Req", "CTL-053")]
    public async Task Cancel_ByBobOnEitherInstance_IsNotFoundAndTaskKeepsRunning()
    {
        var alice = Token(NewUser("alice"));
        var bob = Token(NewUser("bob"));
        var id = (await _first.SleepAsync(60, alice)).TaskId!;

        try
        {
            var unknown = Guid.NewGuid().ToString("N");
            foreach (var instance in new[] { _first, _second })
            {
                var other = await instance.CancelAsync(id, bob);
                var none = await instance.CancelAsync(unknown, bob);
                Assert.Equal(-32602, other.ErrorCode);
                Assert.Equal(none.ErrorMessage!.Replace(unknown, "<id>"), other.ErrorMessage!.Replace(id, "<id>"));
            }

            Assert.Contains((await _second.GetAsync(id, alice)).TaskStatus, ActiveStatuses);
            Assert.Contains((await _first.GetAsync(id, alice)).TaskStatus, ActiveStatuses);
        }
        finally
        {
            await _first.CancelAsync(id, alice);
        }
    }

    [Fact]
    [Trait("Req", "REF-022")]
    [Trait("Req", "HST-045")]
    [Trait("Req", "CTL-053")]
    public async Task Cancel_ByAliceOnOtherInstance_EndsEveryTaskCancelled()
    {
        // Several tasks, so that both instances run some: a cancel that reaches an instance other than the
        // one that runs the task has to cross the broker (the Cancelled signal, CTL-053).
        var alice = Token(NewUser("alice"));
        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add((await _first.SleepAsync(60, alice)).TaskId!);
        }

        foreach (var id in ids)
        {
            var ack = await _second.CancelAsync(id, alice);
            Assert.Null(ack.ErrorCode);
        }

        foreach (var id in ids)
        {
            var done = await _first.WaitForStatusAsync(id, alice, "cancelled");
            Assert.Equal("cancelled", done.TaskStatus);
        }
    }

    [Fact]
    [Trait("Req", "REF-022")]
    [Trait("Req", "HST-045")]
    public async Task Cancel_ByAliceOnFirstInstance_TaskCreatedOnSecond_EndsCancelled()
    {
        var alice = Token(NewUser("alice"));
        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add((await _second.SleepAsync(60, alice)).TaskId!);
        }

        foreach (var id in ids)
        {
            Assert.Null((await _first.CancelAsync(id, alice)).ErrorCode);
        }

        foreach (var id in ids)
        {
            Assert.Equal("cancelled", (await _second.WaitForStatusAsync(id, alice, "cancelled")).TaskStatus);
        }
    }

    [Fact]
    [Trait("Req", "REF-020")]
    [Trait("Req", "CTL-054")]
    public async Task ShortTask_CreatedOnOneInstance_CompletesWhicheverInstanceRunsIt()
    {
        var alice = Token(NewUser("alice"));
        var ids = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add((await _first.SleepAsync(1, alice)).TaskId!);
        }

        foreach (var id in ids)
        {
            var done = await _second.WaitForStatusAsync(id, alice, TimeSpan.FromSeconds(121), "completed", "failed", "cancelled");
            Assert.Equal("completed", done.TaskStatus);
            Assert.Equal("slept 1 s", done.ResultText);
        }
    }
}
