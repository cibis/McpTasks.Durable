using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Durable.Tests.Protocol;

#pragma warning disable MCPEXP002 // The alternate-result filters are experimental in the SDK.

public sealed class PipelineTests
{
    private static McpRequestInvocationFilter<CallToolRequestParams, ResultOrAlternate<CallToolResult>> PassThrough() =>
        (request, next, cancellationToken) => next(request, cancellationToken);

    [Fact]
    [Trait("Req", "PRO-014")]
    public async Task Startup_PipelineAsRegistered_Succeeds()
    {
        await using var harness = new ProtocolHarness();

        await harness.StartAsync();
    }

    [Fact]
    [Trait("Req", "PRO-014")]
    public async Task Startup_HostFiltersBeforeAndAfterThePipeline_Succeeds()
    {
        await using var harness = new ProtocolHarness(
            services: services => services.PostConfigure<McpServerOptions>(options =>
            {
                var filters = options.Filters.Request.CallToolWithAlternateFilters;
                filters.Insert(0, PassThrough());
                filters.Add(PassThrough());
            }));

        await harness.StartAsync();
    }

    [Theory]
    [Trait("Req", "PRO-014")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Startup_FilterBetweenThePipelineFilters_Fails(int position)
    {
        await using var harness = new ProtocolHarness(
            services: services => services.PostConfigure<McpServerOptions>(
                options => options.Filters.Request.CallToolWithAlternateFilters.Insert(position, PassThrough())));

        await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);
    }

    [Theory]
    [Trait("Req", "PRO-014")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Startup_PipelineFilterMissing_Fails(int removed)
    {
        await using var harness = new ProtocolHarness(
            services: services => services.PostConfigure<McpServerOptions>(
                options => options.Filters.Request.CallToolWithAlternateFilters.RemoveAt(removed)));

        await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);
    }

    [Fact]
    [Trait("Req", "PRO-014")]
    public async Task Startup_PipelineFiltersOutOfOrder_Fails()
    {
        await using var harness = new ProtocolHarness(
            services: services => services.PostConfigure<McpServerOptions>(options =>
            {
                var filters = options.Filters.Request.CallToolWithAlternateFilters;
                (filters[0], filters[2]) = (filters[2], filters[0]);
            }));

        await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);
    }

    [Theory]
    [Trait("Req", "PRO-014")]
    [Trait("Req", "HST-002")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_SecondWithTasks_FailsNamingBothRegistrations(bool before)
    {
        void AddOwnTasks(IMcpServerBuilder builder) => builder.WithTasks(new InMemoryMcpTaskStore());

        await using var harness = before
            ? new ProtocolHarness(beforeProtocol: AddOwnTasks)
            : new ProtocolHarness(afterProtocol: AddOwnTasks);

        var exception = await Assert.ThrowsAnyAsync<Exception>(harness.StartAsync);

        Assert.Contains("WithTasks", exception.Message, StringComparison.Ordinal);
        Assert.Contains("WithDurableTasks", exception.Message, StringComparison.Ordinal);
    }
}
