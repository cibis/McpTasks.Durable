using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using McpTasks.Durable.Tests.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Hosting;

/// <summary>Optional request protection (HST-040, HST-041) and the owner options (HST-042 to HST-044).</summary>
public sealed class ProtectionAndOwnerOptionsTests
{
    private const string Issuer = "https://issuer.example";

    private static ClaimsPrincipal User(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    private static void NoProtection(HostingSetup setup)
    {
        setup.UseDataProtection = false;
        setup.AddDataProtection = false;
    }

    private static async Task<NewTask> CallAsync(HostingHarness harness, ClaimsPrincipal? user)
    {
        await harness.StartAsync();
        await using var connection = McpTestConnection.Open(
            harness.Services,
            harness.Services.GetRequiredService<IOptions<McpServerOptions>>().Value);
        _ = (await Send(connection, user)).Success;
        return Assert.Single(harness.Log.Of(Calls.Enqueue)).Argument<NewTask>(0);
    }

    private static Task<McpReply> Send(McpTestConnection connection, ClaimsPrincipal? user) =>
        connection.SendAsync(
            "tools/call",
            new JsonObject
            {
                ["name"] = "work",
                ["arguments"] = new JsonObject(),
                ["_meta"] = McpTestConnection.Meta(),
            },
            user);

    private static async Task<McpReply> RefusedAsync(HostingHarness harness, ClaimsPrincipal? user)
    {
        await harness.StartAsync();
        await using var connection = McpTestConnection.Open(
            harness.Services,
            harness.Services.GetRequiredService<IOptions<McpServerOptions>>().Value);
        return await Send(connection, user);
    }

    private static int Warnings(HostingHarness harness, int eventId) =>
        harness.Logs.Entries.Count(e => e.Level == LogLevel.Warning && e.EventId == eventId);

    // ---- HST-040 / HST-041: the protector

    [Fact]
    [Trait("Req", "HST-040")]
    public async Task NoProtector_NothingConfigured_StoresPlainJsonAndNeedsNoDataProtection()
    {
        await using var harness = new HostingHarness(NoProtection);

        Assert.Null(harness.Services.GetService<IMcpTaskRequestProtector>());
        var task = await CallAsync(harness, User(("iss", Issuer), ("sub", "alice")));

        Assert.Equal("2", task.ToolVersion);
        var json = JsonNode.Parse(task.Request.Span)!;
        Assert.Contains("work", json.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "HST-040")]
    [Trait("Req", "HST-041")]
    public async Task UseDataProtection_OnTheOptions_ProtectsTheStoredRequest()
    {
        await using var harness = new HostingHarness();

        Assert.NotNull(harness.Services.GetService<IMcpTaskRequestProtector>());
        var task = await CallAsync(harness, User(("iss", Issuer), ("sub", "alice")));

        Assert.Equal("1", task.ToolVersion);
        var text = Encoding.UTF8.GetString(task.Request.Span);
        Assert.DoesNotContain("work", text, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", text, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Req", "HST-040")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisteredProtector_BeforeOrAfter_WinsOverUseDataProtection(bool before)
    {
        var protector = new RecordingRequestProtector();
        void Register(IMcpServerBuilder builder) =>
            builder.Services.AddSingleton<IMcpTaskRequestProtector>(protector);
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

        Assert.Same(protector, harness.Services.GetService<IMcpTaskRequestProtector>());
        var task = await CallAsync(harness, User(("iss", Issuer), ("sub", "alice")));

        Assert.Equal("1", task.ToolVersion);
        Assert.Equal(1, protector.Protected);
    }

    [Fact]
    [Trait("Req", "HST-040")]
    public async Task RegisteredProtector_WithoutUseDataProtection_IsUsedAndNeedsNoDataProtection()
    {
        var protector = new RecordingRequestProtector();
        await using var harness = new HostingHarness(setup =>
        {
            NoProtection(setup);
            setup.Services = services => services.AddSingleton<IMcpTaskRequestProtector>(protector);
        });

        var task = await CallAsync(harness, User(("iss", Issuer), ("sub", "alice")));

        Assert.Equal("1", task.ToolVersion);
        Assert.Equal(1, protector.Protected);
    }

    [Fact]
    [Trait("Req", "HST-041")]
    public async Task UseDataProtection_WithoutADataProtectionProvider_FailsStartupSayingAddDataProtection()
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var harness = new HostingHarness(setup => setup.AddDataProtection = false);
            await harness.StartAsync();
        });

        Assert.Contains("AddDataProtection", exception.ToString(), StringComparison.Ordinal);
    }

    // ---- HST-042: owner options

    [Fact]
    [Trait("Req", "HST-042")]
    public async Task OwnerBy_AuthenticatedUserWithTheClaim_IsIssuerAndClaimValue()
    {
        await using var harness = new HostingHarness(setup => setup.Options = o => o.OwnerBy("tid"));

        var task = await CallAsync(
            harness, User(("iss", Issuer), ("sub", "alice"), ("tid", "tenant-1")));

        Assert.Equal((Issuer, "tenant-1"), (task.OwnerIssuer, task.OwnerSubject));
    }

    [Theory]
    [Trait("Req", "HST-042")]
    [InlineData("no-claim")]
    [InlineData("empty-claim")]
    [InlineData("no-issuer")]
    [InlineData("unauthenticated")]
    [InlineData("no-user")]
    public async Task OwnerBy_MissingClaimIssuerOrUser_IsRefusedAsInvalidRequest(string kind)
    {
        await using var harness = new HostingHarness(setup => setup.Options = o => o.OwnerBy("tid"));
        ClaimsPrincipal? user = kind switch
        {
            "no-claim" => User(("iss", Issuer), ("sub", "alice")),
            "empty-claim" => User(("iss", Issuer), ("tid", "")),
            "no-issuer" => User(("tid", "t")),
            "unauthenticated" => new ClaimsPrincipal(
                new ClaimsIdentity([new Claim("iss", Issuer), new Claim("tid", "t")])),
            _ => null,
        };

        var reply = await RefusedAsync(harness, user);

        Assert.Equal(-32600, reply.Code);
        Assert.Contains("OwnerBy", reply.Message, StringComparison.Ordinal);
        Assert.Equal(0, harness.Log.Count(Calls.Enqueue));
    }

    [Theory]
    [Trait("Req", "HST-042")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerShared_AuthenticatedOrAnonymous_IsTheSameOwner(bool authenticated)
    {
        await using var harness = new HostingHarness(setup => setup.Options = o => o.OwnerShared("team"));

        var task = await CallAsync(
            harness, authenticated ? User(("iss", Issuer), ("sub", "alice")) : null);

        Assert.Equal(("mcptasks:shared", "team"), (task.OwnerIssuer, task.OwnerSubject));
    }

    [Fact]
    [Trait("Req", "HST-042")]
    public void OwnerOptions_EmptyOrNullArgument_Throw()
    {
        var options = new DurableTasksOptions();

        Assert.ThrowsAny<ArgumentException>(() => options.OwnerBy(""));
        Assert.ThrowsAny<ArgumentException>(() => options.OwnerBy(null!));
        Assert.ThrowsAny<ArgumentException>(() => options.OwnerShared(""));
        Assert.ThrowsAny<ArgumentException>(() => options.OwnerShared(null!));
    }

    [Fact]
    [Trait("Req", "HST-042")]
    public async Task OwnerOptions_OwnerSharedAfterOwnerBy_LastWins()
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.OwnerBy("tid").OwnerShared("team"));

        var task = await CallAsync(harness, User(("iss", Issuer), ("tid", "tenant-1")));

        Assert.Equal(("mcptasks:shared", "team"), (task.OwnerIssuer, task.OwnerSubject));
    }

    [Fact]
    [Trait("Req", "HST-042")]
    [Trait("Req", "HST-044")]
    public async Task OwnerOptions_OwnerByAfterOwnerShared_LastWinsAndNoSharedWarning()
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.OwnerShared("team").OwnerBy("tid"));

        var task = await CallAsync(harness, User(("iss", Issuer), ("tid", "tenant-1")));

        Assert.Equal((Issuer, "tenant-1"), (task.OwnerIssuer, task.OwnerSubject));
        Assert.Equal(0, Warnings(harness, 4));
    }

    [Theory]
    [Trait("Req", "HST-042")]
    [Trait("Req", "HST-030")]
    [Trait("Req", "HST-044")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisteredResolver_WinsOverOwnerShared_AndNoSharedWarning(bool before)
    {
        var resolver = new FakeOwnerResolver(new CallLog(new FakeTimeProvider()))
        {
            OnResolve = _ => new McpTaskOwner("tenant", "blue"),
        };
        void Register(IMcpServerBuilder builder) =>
            builder.Services.AddSingleton<IMcpTaskOwnerResolver>(resolver);
        await using var harness = new HostingHarness(setup =>
        {
            setup.Options = o => o.OwnerShared("team");
            if (before)
            {
                setup.BeforeDurableTasks = Register;
            }
            else
            {
                setup.AfterDurableTasks = Register;
            }
        });

        var task = await CallAsync(harness, null);

        Assert.Equal(("tenant", "blue"), (task.OwnerIssuer, task.OwnerSubject));
        Assert.Equal(0, Warnings(harness, 4));
    }

    // ---- HST-043 / HST-044: the warnings

    [Fact]
    [Trait("Req", "HST-043")]
    public async Task Startup_WithNoProtector_LogsOneUnencryptedWarning()
    {
        await using var harness = new HostingHarness(NoProtection);

        await harness.StartAsync();

        var entry = Assert.Single(
            harness.Logs.Entries, e => e.Level == LogLevel.Warning && e.EventId == 3);
        Assert.Contains("DD-12", entry.Message, StringComparison.Ordinal);
        Assert.Contains("UseDataProtection", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "HST-043")]
    public async Task Startup_WithTheKeyRingProtector_LogsNoUnencryptedWarning()
    {
        await using var harness = new HostingHarness();

        await harness.StartAsync();

        Assert.Equal(0, Warnings(harness, 3));
    }

    [Fact]
    [Trait("Req", "HST-043")]
    public async Task Startup_WithARegisteredProtector_LogsNoUnencryptedWarning()
    {
        await using var harness = new HostingHarness(setup =>
        {
            NoProtection(setup);
            setup.Services = services =>
                services.AddSingleton<IMcpTaskRequestProtector>(new RecordingRequestProtector());
        });

        await harness.StartAsync();

        Assert.Equal(0, Warnings(harness, 3));
    }

    [Fact]
    [Trait("Req", "HST-044")]
    public async Task Startup_WithOwnerShared_LogsOneSharedOwnerWarning()
    {
        await using var harness = new HostingHarness(setup => setup.Options = o => o.OwnerShared("team"));

        await harness.StartAsync();

        Assert.Equal(1, Warnings(harness, 4));
    }

    [Fact]
    [Trait("Req", "HST-044")]
    public async Task Startup_WithTheDefaultOwner_LogsNoSharedOwnerWarning()
    {
        await using var harness = new HostingHarness();

        await harness.StartAsync();

        Assert.Equal(0, Warnings(harness, 4));
    }
}
