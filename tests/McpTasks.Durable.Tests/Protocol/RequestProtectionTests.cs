using System.Text;
using System.Text.Json.Nodes;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>The stored request with and without a protector (PRO-009, PRO-052, PRO-056, PRO-071).</summary>
public sealed class RequestProtectionTests
{
    [Fact]
    [Trait("Req", "PRO-009")]
    [Trait("Req", "PRO-056")]
    public async Task StoredRequest_WithoutAProtector_IsPlainJsonWithVersionTwo()
    {
        await using var harness = new ProtocolHarness(plain: true);
        harness.Owners.OnResolve = _ => new("https://issuer.example", "alice");

        var task = await harness.AdmitAsync(new JsonObject { ["note"] = "hello" });

        Assert.Equal("2", task.ToolVersion);
        var json = JsonNode.Parse(task.Request.Span);
        Assert.NotNull(json);
        var text = Encoding.UTF8.GetString(task.Request.Span);
        Assert.Contains(ProtocolHarness.ToolName, text, StringComparison.Ordinal);
        Assert.Contains("hello", text, StringComparison.Ordinal);
        Assert.Contains("alice", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "PRO-009")]
    public async Task Protocol_WithoutAProtector_NeedsNoDataProtectionServices()
    {
        await using var harness = new ProtocolHarness(plain: true);

        Assert.Null(harness.Services.GetService<IDataProtectionProvider>());
        Assert.Null(harness.Services.GetService<IMcpTaskRequestProtector>());
        var task = await harness.AdmitAsync();
        string? name = null;
        harness.Tool = (_, context, _, _) =>
        {
            name = context.Params!.Name;
            return Task.FromResult(ProtocolHarness.TextResult("ok"));
        };

        var outcome = await harness.InvokeAsync(task);

        Assert.False(outcome.Failed);
        Assert.Equal(ProtocolHarness.ToolName, name);
    }

    [Fact]
    [Trait("Req", "PRO-009")]
    public async Task StoredRequest_WithAProtector_IsVersionOneAndHidesTheToolName()
    {
        await using var harness = new ProtocolHarness();

        var task = await harness.AdmitAsync();

        Assert.Equal("1", task.ToolVersion);
        Assert.DoesNotContain(
            ProtocolHarness.ToolName,
            Encoding.Latin1.GetString(task.Request.Span),
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "PRO-009")]
    [Trait("Req", "PRO-052")]
    public async Task CustomProtector_StoreAndClaim_IsCalledForBoth()
    {
        var protector = new RecordingRequestProtector();
        await using var harness = new ProtocolHarness(
            plain: true,
            services: services => services.AddSingleton<IMcpTaskRequestProtector>(protector));

        var task = await harness.AdmitAsync();

        Assert.Equal("1", task.ToolVersion);
        Assert.Equal(1, protector.Protected);
        Assert.Equal(0, protector.Unprotected);

        var outcome = await harness.InvokeAsync(task);

        Assert.False(outcome.Failed);
        Assert.Equal(1, protector.Unprotected);
        Assert.Equal(1, harness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-071")]
    public async Task Invoker_PlainRequestOnAnInstanceWithAProtector_IsRefused()
    {
        await using var plain = new ProtocolHarness(plain: true);
        await using var protectedHarness = new ProtocolHarness();
        var claimed = await plain.AdmitAsync();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => protectedHarness.InvokeAsync(claimed));

        Assert.Contains("drain", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, protectedHarness.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-071")]
    public async Task Invoker_ProtectedRequestOnAnInstanceWithoutAProtector_IsRefused()
    {
        await using var protectedHarness = new ProtocolHarness();
        await using var plain = new ProtocolHarness(plain: true);
        var claimed = await protectedHarness.AdmitAsync();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => plain.InvokeAsync(claimed));

        Assert.Contains("drain", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, plain.ToolRuns);
    }

    [Fact]
    [Trait("Req", "PRO-071")]
    [Trait("Req", "PRO-052")]
    public async Task Invoker_RequestThatFailsToUnprotect_IsRefused()
    {
        await using var harness = new ProtocolHarness();
        var claimed = await harness.AdmitAsync();
        var tampered = claimed.Request.ToArray();
        tampered[^1] ^= 0xFF;

        await Assert.ThrowsAnyAsync<Exception>(
            () => harness.InvokeAsync(claimed with { Request = tampered }));

        Assert.Equal(0, harness.ToolRuns);
    }
}
