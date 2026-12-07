using System.Security.Claims;
using System.Text.Json.Nodes;
using McpTasks.Durable.ControlPlane.Contracts;
using McpTasks.Durable.Execution.Contracts;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using McpTasks.Durable.Tests.Protocol;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Hosting;

#pragma warning disable MCPEXP002 // The alternate-result filters are experimental in the SDK.

public sealed class RegistrationTests
{
    private static ClaimsPrincipal User(string? authentication, params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), authentication));

    private static ClaimsPrincipal Alice() =>
        User("test", ("iss", "https://issuer.example"), ("sub", "alice"));

    private static Task<McpReply> CallAsync(McpTestConnection connection, ClaimsPrincipal? user) =>
        connection.SendAsync(
            "tools/call",
            new JsonObject
            {
                ["name"] = "work",
                ["arguments"] = new JsonObject(),
                ["_meta"] = McpTestConnection.Meta(),
            },
            user);

    private static McpTestConnection Connect(HostingHarness harness) => McpTestConnection.Open(
        harness.Services,
        harness.Services.GetRequiredService<IOptions<McpServerOptions>>().Value);

    private static Task<McpReply> TaskAsync(
        McpTestConnection connection, string method, ClaimsPrincipal? user)
    {
        var parameters = new JsonObject
        {
            ["taskId"] = Guid.NewGuid().ToString("N"),
            ["_meta"] = McpTestConnection.Meta(),
        };
        if (method == "tasks/update")
        {
            parameters["inputResponses"] = new JsonObject
            {
                [Guid.NewGuid().ToString("N")] = new JsonObject { ["action"] = "accept" },
            };
        }

        return connection.SendAsync(method, parameters, user);
    }

    [Fact]
    [Trait("Req", "HST-001")]
    public async Task WithDurableTasks_AloneWithAProvider_BuildsWithServiceValidation()
    {
        await using var harness = new HostingHarness();

        await using var services = harness.Descriptors.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.Same(harness.Provider, services.GetRequiredService<ITaskStorageProvider>());
        Assert.NotNull(services.GetRequiredService<ITaskReader>());
        Assert.NotNull(services.GetRequiredService<ITaskStatements>());
        Assert.NotNull(services.GetRequiredService<ITaskExecutor>());
        Assert.NotNull(services.GetRequiredService<ICancellationRegistry>());
        Assert.NotNull(services.GetRequiredService<ISlotAccounting>());
        Assert.NotNull(services.GetRequiredService<ITaskToolInvoker>());
        Assert.NotNull(services.GetRequiredService<ITaskToolCatalog>());
        Assert.NotNull(services.GetRequiredService<IMcpTasksMetrics>());
        Assert.NotNull(services.GetRequiredService<IInstanceState>());
        Assert.NotNull(services.GetRequiredService<IAdmissionStatisticsSource>());
        Assert.NotNull(services.GetRequiredService<IDrainControl>());
        Assert.NotNull(services.GetRequiredService<IMcpTaskOwnerResolver>());
        Assert.NotNull(services.GetRequiredService<IDataProtectionProvider>());
        Assert.NotNull(services.GetRequiredService<TimeProvider>());
    }

    [Fact]
    [Trait("Req", "HST-001")]
    [Trait("Req", "HST-002")]
    public async Task WithDurableTasks_Alone_RunsTheWholePipeline()
    {
        await using var harness = new HostingHarness();
        await harness.StartAsync();
        var options = harness.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        await using var connection = Connect(harness);

        var reply = await CallAsync(connection, Alice());

        Assert.Equal("task", reply.Success["resultType"]!.GetValue<string>());
        Assert.Equal(1, harness.Log.Count(Calls.Enqueue));
        // The library's two filters around the one filter of the SDK's task support.
        Assert.Equal(3, options.Filters.Request.CallToolWithAlternateFilters.Count);
        await HostingHarness.UntilAsync(() => harness.Log.Count(Calls.Register) > 0, "the registration");
        await HostingHarness.UntilAsync(() => harness.Log.Count(Calls.Claim) > 0, "a claim");
    }

    [Fact]
    [Trait("Req", "HST-001")]
    public void WithDurableTasks_Call_ReturnsTheBuilder()
    {
        var builder = new ServiceCollection().AddMcpServer();

        Assert.Same(builder, builder.WithDurableTasks(_ => { }));
    }

    [Theory]
    [Trait("Req", "HST-002")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_HostAlsoCallsWithTasks_FailsNamingBoth(bool before)
    {
        void AddOwnTasks(IMcpServerBuilder builder) => builder.WithTasks(new InMemoryMcpTaskStore());

        await using var harness = new HostingHarness(setup =>
        {
            if (before)
            {
                setup.BeforeDurableTasks = AddOwnTasks;
            }
            else
            {
                setup.AfterDurableTasks = AddOwnTasks;
            }
        });

        var exception = await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);

        Assert.Contains("WithTasks", exception.Message, StringComparison.Ordinal);
        Assert.Contains("WithDurableTasks", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, harness.Log.Count(Calls.Register));
    }

    [Fact]
    [Trait("Req", "HST-003")]
    public void CorePackage_PublicTypes_AreAllInHostingContracts()
    {
        var elsewhere = typeof(DurableTasksOptions).Assembly.GetExportedTypes()
            .Where(t => t.Namespace != typeof(DurableTasksOptions).Namespace)
            .Select(t => t.FullName);

        Assert.Empty(elsewhere);
    }

    [Fact]
    [Trait("Req", "HST-004")]
    public async Task Startup_NoProvider_FailsNamingBothPackages()
    {
        await using var harness = new HostingHarness(setup => setup.WithProvider = false);

        var exception = await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);

        Assert.Contains("McpTasks.Durable.PostgreSql", exception.Message, StringComparison.Ordinal);
        Assert.Contains("McpTasks.Durable.SqlServer", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "HST-004")]
    public async Task Provider_SelectedTwice_TheLastWinsAndIsCreatedOnce()
    {
        var log = new CallLog(new FakeTimeProvider());
        var second = new FakeStorageProvider(log);
        var created = 0;
        var firstCreated = 0;
        await using var harness = new HostingHarness(setup =>
        {
            setup.WithProvider = false;
            setup.Options = o => o.StorageProviderFactory = _ =>
            {
                Interlocked.Increment(ref firstCreated);
                return new FakeStorageProvider(log);
            };
            setup.AfterDurableTasks = builder => builder.WithDurableTasks(
                o => o.StorageProviderFactory = _ =>
                {
                    Interlocked.Increment(ref created);
                    return second;
                });
        });
        await harness.StartAsync();

        _ = harness.Options;
        Assert.Same(second, harness.Services.GetRequiredService<ITaskStorageProvider>());
        Assert.Same(second, harness.Services.GetRequiredService<ITaskStorageProvider>());

        Assert.Equal(1, created);
        Assert.Equal(0, firstCreated);
    }

    [Fact]
    [Trait("Req", "HST-005")]
    public async Task WithDurableTasks_CalledAgain_RegistersNothingTwice()
    {
        var added = new List<ServiceDescriptor>();
        await using var harness = new HostingHarness(setup => setup.AfterDurableTasks = builder =>
        {
            var before = builder.Services.ToHashSet();
            builder.WithDurableTasks(o => o.MaxQueuedTasks = 7);
            added.AddRange(builder.Services.Where(d => !before.Contains(d)));
        });

        await harness.StartAsync();

        Assert.True(added.Count <= 1, string.Join(", ", added.Select(d => d.ServiceType.Name)));
        Assert.All(added, d => Assert.Contains(typeof(DurableTasksOptions), d.ServiceType.GenericTypeArguments));
        Assert.Equal(7, harness.Options.MaxQueuedTasks);
        Assert.Equal(
            3,
            harness.Services.GetRequiredService<IOptions<McpServerOptions>>()
                .Value.Filters.Request.CallToolWithAlternateFilters.Count);
    }

    [Fact]
    [Trait("Req", "HST-005")]
    public async Task WithDurableTasks_SeveralDelegates_RunInOrderAfterConfiguration()
    {
        await using var harness = new HostingHarness(setup =>
        {
            setup.Configuration["Tasks:LeaseSeconds"] = "100";
            setup.Configuration["Tasks:MaxQueuedTasks"] = "100";
            setup.Configuration["Tasks:MainPoolMax"] = "100";
            setup.Options = o =>
            {
                o.LeaseSeconds = 120;
                o.MaxQueuedTasks = 120;
            };
            setup.AfterDurableTasks = builder => builder.WithDurableTasks(o => o.MaxQueuedTasks = 130);
        });

        Assert.Equal(120, harness.Options.LeaseSeconds);
        Assert.Equal(130, harness.Options.MaxQueuedTasks);
        Assert.Equal(100, harness.Options.MainPoolMax);
    }

    [Theory]
    [Trait("Req", "HST-030")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerResolver_Registered_DecidesTheOwnerOfEveryRequest(bool before)
    {
        var log = new CallLog(new FakeTimeProvider());
        var resolver = new FakeOwnerResolver(log)
        {
            OnResolve = _ => new McpTaskOwner("tenant", "blue"),
        };
        void Register(IMcpServerBuilder builder) =>
            builder.Services.AddSingleton<IMcpTaskOwnerResolver>(resolver);
        await using var harness = new HostingHarness(setup =>
        {
            if (before)
            {
                setup.BeforeDurableTasks = Register;
            }
            else
            {
                setup.AfterDurableTasks = Register;
            }
        });
        await harness.StartAsync();
        await using var connection = Connect(harness);

        _ = (await CallAsync(connection, Alice())).Success;
        _ = await TaskAsync(connection, "tasks/get", Alice());
        _ = await TaskAsync(connection, "tasks/update", Alice());
        _ = await TaskAsync(connection, "tasks/cancel", Alice());

        var task = Assert.Single(harness.Log.Of(Calls.Enqueue)).Argument<NewTask>(0);
        Assert.Equal(("tenant", "blue"), (task.OwnerIssuer, task.OwnerSubject));
        Assert.Equal(4, log.Count(Calls.ResolveOwner));
        var reads = harness.Log.Of(Calls.Read);
        Assert.NotEmpty(reads);
        Assert.All(reads, r => Assert.Equal(
            ("tenant", "blue"), (r.Argument<string>(2), r.Argument<string>(3))));
    }

    [Theory]
    [Trait("Req", "HST-038")]
    [Trait("Req", "HST-030")]
    [InlineData("sub")]
    [InlineData("name-identifier")]
    [InlineData("both")]
    public async Task DefaultOwner_AuthenticatedUser_IsIssuerAndSubject(string claims)
    {
        await using var harness = new HostingHarness();
        await harness.StartAsync();
        await using var connection = Connect(harness);
        var user = claims switch
        {
            "sub" => Alice(),
            "name-identifier" => User(
                "test", ("iss", "https://issuer.example"), (ClaimTypes.NameIdentifier, "alice")),
            _ => User(
                "test",
                ("iss", "https://issuer.example"),
                (ClaimTypes.NameIdentifier, "other"),
                ("sub", "alice")),
        };

        _ = (await CallAsync(connection, user)).Success;

        var task = Assert.Single(harness.Log.Of(Calls.Enqueue)).Argument<NewTask>(0);
        Assert.Equal(("https://issuer.example", "alice"), (task.OwnerIssuer, task.OwnerSubject));
    }

    [Theory]
    [Trait("Req", "HST-038")]
    [Trait("Req", "PRO-015")]
    [InlineData("tools/call", "none")]
    [InlineData("tools/call", "no-issuer")]
    [InlineData("tools/call", "no-subject")]
    [InlineData("tools/call", "empty-issuer")]
    [InlineData("tools/call", "empty-subject")]
    [InlineData("tools/call", "unauthenticated")]
    [InlineData("tools/call", "primary-unauthenticated")]
    [InlineData("tasks/get", "none")]
    [InlineData("tasks/update", "unauthenticated")]
    [InlineData("tasks/cancel", "no-subject")]
    public async Task DefaultOwner_NoIssuerOrSubject_IsAnInvalidRequest(string method, string kind)
    {
        await using var harness = new HostingHarness();
        await harness.StartAsync();
        await using var connection = Connect(harness);
        (string, string) issuer = ("iss", "https://issuer.example");
        (string, string) subject = ("sub", "alice");
        var user = kind switch
        {
            "none" => null,
            "no-issuer" => User("test", subject),
            "no-subject" => User("test", issuer),
            "empty-issuer" => User("test", ("iss", ""), subject),
            "empty-subject" => User("test", issuer, ("sub", "")),
            "unauthenticated" => User(null, issuer, subject),
            _ => new ClaimsPrincipal(
            [
                new ClaimsIdentity([new Claim("iss", "x"), new Claim("sub", "y")]),
                new ClaimsIdentity([new Claim("iss", "x"), new Claim("sub", "y")], "test"),
            ]),
        };

        var reply = method == "tools/call"
            ? await CallAsync(connection, user)
            : await TaskAsync(connection, method, user);

        Assert.Equal(-32600, reply.Code);
        Assert.Contains("IMcpTaskOwnerResolver", reply.Message, StringComparison.Ordinal);
        Assert.Contains("OwnerBy", reply.Message, StringComparison.Ordinal);
        Assert.Contains("OwnerShared", reply.Message, StringComparison.Ordinal);
        Assert.Null(reply.Data?["retryAfterSeconds"]);
        Assert.Null(reply.Data?["reason"]);
        Assert.Equal(0, harness.Log.Count(Calls.Enqueue));
        Assert.Equal(0, harness.Log.Count(Calls.Read));
        Assert.Equal(0, harness.Log.Count(Calls.Move));
        Assert.Equal(0, harness.Log.Count(Calls.WriteAnswer));
    }
}
