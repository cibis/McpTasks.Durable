using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Protocol.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Tests.Hosting;

/// <summary>The option <c>AllowedOrigins</c> (HST-039).</summary>
public sealed class AllowedOriginsTests
{
    private const string First = "https://first.example";
    private const string Second = "http://second.example:8080";
    private const string Added = "https://added.example";

    private static IList<string> Reached(HostingHarness harness) =>
        harness.Services.GetRequiredService<IOptions<OriginCheckOptions>>().Value.AllowedOrigins;

    private static void Configure(HostingSetup setup)
    {
        setup.Configuration["Tasks:AllowedOrigins:0"] = First;
        setup.Configuration["Tasks:AllowedOrigins:1"] = Second;
    }

    [Fact]
    [Trait("Req", "HST-039")]
    [Trait("Req", "HST-010")]
    public async Task AllowedOrigins_NothingSet_IsEmpty()
    {
        await using var harness = new HostingHarness();

        await harness.StartAsync();

        Assert.Empty(harness.Options.AllowedOrigins);
        Assert.Empty(Reached(harness));
    }

    [Fact]
    [Trait("Req", "HST-039")]
    [Trait("Req", "HST-010")]
    [Trait("Req", "PRO-060")]
    public async Task AllowedOrigins_Configured_AreBoundAndReachTheOriginCheck()
    {
        await using var harness = new HostingHarness(Configure);

        await harness.StartAsync();

        Assert.Equal([First, Second], harness.Options.AllowedOrigins);
        Assert.Equal([First, Second], Reached(harness));
    }

    [Fact]
    [Trait("Req", "HST-039")]
    [Trait("Req", "HST-010")]
    public async Task AllowedOrigins_AddedByTheDelegate_JoinTheConfiguredOnes()
    {
        await using var harness = new HostingHarness(setup =>
        {
            Configure(setup);
            setup.Options = o => o.AllowedOrigins.Add(Added);
        });

        Assert.Equal([First, Second, Added], harness.Options.AllowedOrigins);
        Assert.Equal([First, Second, Added], Reached(harness));
    }

    [Theory]
    [Trait("Req", "HST-039")]
    [Trait("Req", "HST-010")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowedOrigins_ClearedByTheDelegate_DropTheConfiguredOnes(bool thenAdds)
    {
        await using var harness = new HostingHarness(setup =>
        {
            Configure(setup);
            setup.Options = o =>
            {
                o.AllowedOrigins.Clear();
                if (thenAdds)
                {
                    o.AllowedOrigins.Add(Added);
                }
            };
        });

        string[] expected = thenAdds ? [Added] : [];
        Assert.Equal(expected, harness.Options.AllowedOrigins);
        Assert.Equal(expected, Reached(harness));
    }

    [Fact]
    [Trait("Req", "HST-039")]
    [Trait("Req", "HST-005")]
    public async Task AllowedOrigins_WithDurableTasksCalledAgain_HoldsNoEntryTwice()
    {
        await using var harness = new HostingHarness(setup =>
        {
            Configure(setup);
            setup.Options = o => o.AllowedOrigins.Add(Added);
            setup.AfterDurableTasks = server => server.WithDurableTasks(_ => { });
        });

        Assert.Equal([First, Second, Added], harness.Options.AllowedOrigins);
        Assert.Equal([First, Second, Added], Reached(harness));
    }

    [Theory]
    [Trait("Req", "HST-039")]
    [InlineData("https://app.example")]
    [InlineData("HTTPS://APP.Example")]
    [InlineData("http://localhost")]
    [InlineData("http://localhost:5173")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://[::1]:3000")]
    // The default port of the other scheme is not this one's.
    [InlineData("https://app.example:80")]
    [InlineData("http://app.example:443")]
    // An international host name as punycode.
    [InlineData("https://xn--bcher-kva.example")]
    // Any scheme.
    [InlineData("app://client")]
    [InlineData("chrome-extension://abcdefghijklmnop")]
    public async Task Startup_ValidOrigin_Succeeds(string origin)
    {
        await using var harness = new HostingHarness(
            setup => setup.Options = o => o.AllowedOrigins.Add(origin));

        await harness.StartAsync();

        Assert.Equal([origin], Reached(harness));
    }

    [Theory]
    [Trait("Req", "HST-039")]
    [InlineData("https://app.example/", false)]
    [InlineData("https://app.example/path", false)]
    [InlineData("https://app.example?query=1", false)]
    [InlineData("https://app.example#part", false)]
    [InlineData("https://app.example:443", false)]
    [InlineData("http://app.example:80", false)]
    [InlineData("*", false)]
    [InlineData("null", false)]
    [InlineData("app.example", false)]
    [InlineData("//app.example", false)]
    [InlineData("/app", false)]
    [InlineData("https://", false)]
    [InlineData("mailto:someone@app.example", false)]
    [InlineData("file:///tmp", false)]
    [InlineData("https://user@app.example", false)]
    [InlineData("https://user:password@app.example", false)]
    [InlineData("https://bücher.example", false)]
    [InlineData(" https://app.example", false)]
    [InlineData("https://app.example ", false)]
    [InlineData("https://app.example,https://other.example", false)]
    [InlineData("", false)]
    [InlineData("https://app.example/", true)]
    [InlineData("*", true)]
    public async Task Startup_InvalidOrigin_FailsNamingTheEntry(string origin, bool configured)
    {
        await using var harness = new HostingHarness(setup =>
        {
            // Beside a valid entry, which is not enough.
            setup.Configuration["Tasks:AllowedOrigins:0"] = First;
            if (configured)
            {
                setup.Configuration["Tasks:AllowedOrigins:1"] = origin;
            }
            else
            {
                setup.Options = o => o.AllowedOrigins.Add(origin);
            }
        });

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(harness.StartAsync);

        Assert.Contains(origin, exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, harness.Log.Count(Calls.Register));
    }
}
