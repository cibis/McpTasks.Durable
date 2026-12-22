// Compiled into both provider test projects.
using System.Diagnostics;
using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;
using McpTasks.Durable.Tests.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
#if SQLSERVER_TESTS
using QueuePair = McpTasks.Durable.SqlServer.Tests.Database.ServiceBusQueuePair;
#else
using QueuePair = System.Object;
#endif

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.ControlPlane;
#else
namespace McpTasks.Durable.PostgreSql.Tests.ControlPlane;
#endif

/// <summary>
/// Broker mode end to end (B1): two whole hosts over one database and one broker. The instance the
/// client talks to (A) accepts calls but has no running slot (CTL-023), so every task runs on the
/// other one (B).
/// The broker is the in-memory one; in the SQL Server project, with <c>MCPTASKS_SERVICEBUS_NAMESPACE</c>
/// set, the real Service Bus broker (trait <c>Broker=Real</c>).
/// </summary>
public sealed class BrokerModeTests(TestServer server) : IServerTests
{
    private const string ToolName = "work";

    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Waits, with a deadline, until the condition holds.</summary>
    private static async Task WaitAsync(Func<Task<bool>> condition, string what, TimeSpan? limit = null)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > (limit ?? _limit))
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }

            // At most 4 polls a second, below the default rate limit of tasks/get (5/s, PRO-011), however
            // long the wait; a long wait polls more slowly still.
            await Task.Delay(TimeSpan.FromMilliseconds(limit is null ? 250 : 1_000), Token);
        }
    }

    private static Task<McpReply> CallAsync(McpTestConnection connection) => connection.SendAsync(
        "tools/call",
        new JsonObject { ["name"] = ToolName, ["arguments"] = new JsonObject(), ["_meta"] = McpTestConnection.Meta() });

    private static async Task<JsonObject> GetAsync(McpTestConnection connection, string taskId) =>
        (await connection.SendAsync(
            "tasks/get", new JsonObject { ["taskId"] = taskId, ["_meta"] = McpTestConnection.Meta() })).Success;

    private static async Task<JsonObject> UntilStatusAsync(
        McpTestConnection connection, string taskId, string status, TimeSpan? limit = null)
    {
        JsonObject? task = null;
        await WaitAsync(
            async () =>
            {
                task = await GetAsync(connection, taskId);
                return task["status"]?.GetValue<string>() == status;
            },
            $"the task to be {status}",
            limit);
        return task!;
    }

    [Fact]
    [Trait("Req", "PRO-072")]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "HST-046")]
    [Trait("Broker", "Real")]
    public async Task Call_EnqueuedOnA_RunsOnBThroughTheWakeUp()
    {
        var database = await server.CreateDatabaseAsync();
        var broker = new InMemorySignalBroker();
        await using var pair = await Pair.StartAsync(database.App, broker);
        var (a, b, client) = (pair.A, pair.B, pair.Client);
        b.Body = static (_, _) => Task.FromResult("ran on B");
        a.Body = static (_, _) => Task.FromResult("ran on A");

        var taskId = (await CallAsync(client)).Success["taskId"]!.GetValue<string>();
        var task = await UntilStatusAsync(client, taskId, "completed");

        Assert.Contains("ran on B", task["result"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(1, a.Runs);
        Assert.Equal(1, b.Runs);
        if (!BrokerUnderTest.IsReal)
        {
            Assert.Contains(new McpTaskWork(ToolName), broker.Announced);
        }
    }

    [Fact]
    [Trait("Req", "CTL-063")]
    [Trait("Req", "CTL-054")]
    [Trait("Req", "PRO-076")]
    public async Task Call_ItsWakeUpLost_RunsOnBAfterTheLeadersWakeUpCheck()
    {
        // Losing a wake-up on purpose needs the in-memory broker.
        Assert.SkipWhen(BrokerUnderTest.IsReal, "Needs the in-memory broker to drop a wake-up.");
        var database = await server.CreateDatabaseAsync();
        var broker = new InMemorySignalBroker();
        await using var pair = await Pair.StartAsync(database.App, broker);
        var (b, client) = (pair.B, pair.Client);
        b.Body = static (_, _) => Task.FromResult("ran on B");
        var announced = broker.Announced.Count;
        broker.DropWork(1);
        var clock = Stopwatch.StartNew();

        var taskId = (await CallAsync(client)).Success["taskId"]!.GetValue<string>();
        var task = await UntilStatusAsync(client, taskId, "completed", TimeSpan.FromSeconds(60));

        // The call's own wake-up was lost; the leader's check, 30 to 40 s after the task was queued
        // (every 10 s, for tasks queued 30 s or more), announced the tool again.
        Assert.Contains("ran on B", task["result"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(1, b.Runs);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(28), $"Completed after {clock.Elapsed}.");
        Assert.True(broker.Announced.Skip(announced).Count(w => w == new McpTaskWork(ToolName)) >= 2);
        Assert.Contains(
            broker.LeaderSent,
            s => s.Kind == McpTaskSignalKind.TaskQueued && s.TaskId.ToString("N") == taskId);
    }

    [Fact]
    [Trait("Req", "PRO-073")]
    [Trait("Req", "CTL-053")]
    [Trait("Broker", "Real")]
    public async Task Cancel_OnAOfATaskRunningOnB_StopsItThroughTheSignal()
    {
        var database = await server.CreateDatabaseAsync();
        var broker = new InMemorySignalBroker();
        await using var pair = await Pair.StartAsync(database.App, broker);
        var (b, client) = (pair.B, pair.Client);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Body = async (_, cancellationToken) =>
        {
            await using var registration = cancellationToken.Register(() => stopped.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return "never";
        };
        var taskId = (await CallAsync(client)).Success["taskId"]!.GetValue<string>();
        await started.Task.WaitAsync(_limit, Token);

        var reply = await client.SendAsync(
            "tasks/cancel", new JsonObject { ["taskId"] = taskId, ["_meta"] = McpTestConnection.Meta() });

        Assert.Equal("complete", reply.Success["resultType"]!.GetValue<string>());
        await stopped.Task.WaitAsync(_limit, Token);
        Assert.Equal("cancelled", (await GetAsync(client, taskId))["status"]!.GetValue<string>());
        if (!BrokerUnderTest.IsReal)
        {
            Assert.Contains(
                broker.Sent,
                s => s.InstanceId == b.InstanceId && s.Signal.Kind == McpTaskSignalKind.Cancelled
                    && s.Signal.TaskId.ToString("N") == taskId);
        }
    }

    [Fact]
    [Trait("Req", "PRO-074")]
    [Trait("Req", "CTL-053")]
    [Trait("Broker", "Real")]
    public async Task Answer_OnAToATaskWaitingOnB_ReachesTheWaitThroughTheSignal()
    {
        var database = await server.CreateDatabaseAsync();
        var broker = new InMemorySignalBroker();
        await using var pair = await Pair.StartAsync(database.App, broker);
        var (b, client) = (pair.B, pair.Client);
        b.Body = static async (mcp, cancellationToken) =>
        {
            var answer = await mcp.ElicitAsync(
                new ElicitRequestParams { Mode = "form", Message = "Name?", RequestedSchema = new() },
                cancellationToken);
            return "answer:" + answer.Action;
        };
        var taskId = (await CallAsync(client)).Success["taskId"]!.GetValue<string>();
        var waiting = await UntilStatusAsync(client, taskId, "input_required");
        var requestKey = Assert.Single(waiting["inputRequests"]!.AsObject()).Key;

        var reply = await client.SendAsync(
            "tasks/update",
            new JsonObject
            {
                ["taskId"] = taskId,
                ["inputResponses"] = new JsonObject { [requestKey] = new JsonObject { ["action"] = "decline" } },
                ["_meta"] = McpTestConnection.Meta(),
            });

        Assert.Equal("complete", reply.Success["resultType"]!.GetValue<string>());
        var task = await UntilStatusAsync(client, taskId, "completed");
        Assert.Contains("answer:decline", task["result"]!.ToJsonString(), StringComparison.Ordinal);
        if (!BrokerUnderTest.IsReal)
        {
            Assert.Contains(
                broker.Sent,
                s => s.InstanceId == b.InstanceId && s.Signal.Kind == McpTaskSignalKind.Answered
                    && s.Signal.TaskId.ToString("N") == taskId && s.Signal.RequestId?.ToString("N") == requestKey);
        }
    }

    /// <summary>
    /// The broker the hosts share: the in-memory one, or in the SQL Server project the Service Bus
    /// broker when <c>MCPTASKS_SERVICEBUS_NAMESPACE</c> names a namespace (signed in with
    /// <c>DefaultAzureCredential</c>), on a queue pair the test takes from <c>ServiceBusQueuePairs</c>
    /// (<c>work</c>/<c>signals</c> unless <c>MCPTASKS_SERVICEBUS_QUEUE_PAIRS</c> names others).
    /// </summary>
    private static class BrokerUnderTest
    {
#if SQLSERVER_TESTS
        public static bool IsReal => ServiceBusQueuePairs.IsReal;
#else
        public static bool IsReal => false;
#endif

        /// <summary>The queue pair of one test's hosts with the real broker; null in memory.</summary>
        public static async Task<QueuePair?> TakeAsync()
        {
#if SQLSERVER_TESTS
            return IsReal ? await ServiceBusQueuePairs.TakeAsync(Token) : null;
#else
            await Task.CompletedTask;
            return null;
#endif
        }

        public static void Register(IServiceCollection services, InMemorySignalBroker memory, QueuePair? queues)
        {
#if SQLSERVER_TESTS
            if (queues is not null)
            {
                ServiceBusQueuePairs.Register(services, queues);
                return;
            }
#else
            _ = queues;
#endif
            services.AddSingleton<IMcpTaskSignalBroker>(memory);
        }

        /// <summary>
        /// With the real broker, after both hosts stopped: takes what the test left on the pair's work
        /// queue, and on the sessions of its instances and of the leader, so that no later test or run
        /// receives it, and frees the pair. Nothing to do in memory.
        /// </summary>
        public static async Task ReturnAsync(QueuePair? queues, IReadOnlyList<Guid> instances)
        {
#if SQLSERVER_TESTS
            if (queues is not null)
            {
                await ServiceBusQueuePairs.ReturnAsync(queues, instances, Token);
            }
#else
            _ = (queues, instances);
            await Task.CompletedTask;
#endif
        }
    }

    /// <summary>
    /// A, started alone, runs one task that never ends in its only running slot; then B starts. From
    /// then on A accepts calls but claims nothing (CTL-023), so every later task runs on B.
    /// </summary>
    private sealed class Pair : IAsyncDisposable
    {
        private readonly QueuePair? _queues;

        private Pair(Node a, Node b, McpTestConnection client, QueuePair? queues)
        {
            A = a;
            B = b;
            Client = client;
            _queues = queues;
        }

        public Node A { get; }

        public Node B { get; }

        public McpTestConnection Client { get; }

        public static async Task<Pair> StartAsync(string connectionString, InMemorySignalBroker broker)
        {
            var queues = await BrokerUnderTest.TakeAsync();
            Node? a = null;
            try
            {
                a = await Node.StartAsync(connectionString, broker, queues, serves: false);
                var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                a.Body = async (_, cancellationToken) =>
                {
                    blocking.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return "never";
                };
                var client = a.Connect();
                _ = (await CallAsync(client)).Success;
                await blocking.Task.WaitAsync(_limit, Token);
                var b = await Node.StartAsync(connectionString, broker, queues, serves: true);
                return new Pair(a, b, client, queues);
            }
            catch
            {
                // A test that never got its pair still frees the queues for the next one.
                List<Guid> instances = [];
                if (a is not null)
                {
                    instances.Add(a.InstanceId);
                    await a.DisposeAsync();
                }

                await BrokerUnderTest.ReturnAsync(queues, instances);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Guid[] instances = [A.InstanceId, B.InstanceId];
            await Client.DisposeAsync();
            await B.DisposeAsync();
            await A.DisposeAsync();
            await BrokerUnderTest.ReturnAsync(_queues, instances);
        }
    }

    /// <summary>One whole host in broker mode, with one tool whose body the test sets.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly IHost _host;
        private int _runs;

        private Node(string connectionString, InMemorySignalBroker broker, QueuePair? queues, bool serves)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                DisableDefaults = true,
                EnvironmentName = Environments.Development,
            });
            BrokerUnderTest.Register(builder.Services, broker, queues);

            builder.Services.AddMcpServer()
                .WithTools([McpServerTool.Create(
                    async (McpServer mcp, CancellationToken cancellationToken) =>
                    {
                        Interlocked.Increment(ref _runs);
                        return await Body(mcp, cancellationToken);
                    },
                    new McpServerToolCreateOptions { Name = ToolName })])
                .WithDurableTasks(options =>
                {
                    Select(options, connectionString);
                    options.OwnerShared("tests");
                    options.TerminationGracePeriodSeconds = 0;
                    options.PreStopEndpoint = "mcptasks-b-" + Guid.NewGuid().ToString("N")[..12];
                    options.HeartbeatIntervalSeconds = 1;
                    options.LeaseSeconds = 30;
                    options.SelfFenceAfterSeconds = 20;
                    if (!serves)
                    {
                        // One running slot, which Pair fills: then it claims nothing (CTL-023).
                        options.MaxConcurrentTasks = 1;
                    }
                });
            _host = builder.Build();
        }

        public Func<McpServer, CancellationToken, Task<string>> Body { get; set; } =
            static (_, _) => Task.FromResult("done");

        public int Runs => Volatile.Read(ref _runs);

        public Guid InstanceId => _host.Services.GetRequiredService<IInstanceState>().InstanceId;

        public static async Task<Node> StartAsync(
            string connectionString, InMemorySignalBroker broker, QueuePair? queues, bool serves)
        {
            var node = new Node(connectionString, broker, queues, serves);
            await node._host.StartAsync(Token);
            var state = node._host.Services.GetRequiredService<IInstanceState>();
            var health = node._host.Services.GetRequiredService<HealthCheckService>();

            // Ready (HST-021) before the first call; in broker mode readiness also waits for the instance's
            // first subscription. The in-memory broker shows the subscription directly as well.
            await WaitAsync(
                async () =>
                    state.IsActive
                    && (BrokerUnderTest.IsReal || broker.IsSubscribed(state.InstanceId))
                    && (await health.CheckHealthAsync(r => r.Tags.Contains("ready"), Token)).Status
                        == HealthStatus.Healthy,
                "the instance to register, subscribe and be ready");
            return node;
        }

        public McpTestConnection Connect() => McpTestConnection.Open(
            _host.Services, _host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value);

        public async ValueTask DisposeAsync()
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await _host.StopAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                // A drain longer than the test is cut short.
            }

            _host.Dispose();
        }
    }
}
