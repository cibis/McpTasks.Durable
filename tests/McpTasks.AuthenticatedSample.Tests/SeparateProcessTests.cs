using McpTasks.AuthenticatedSample.Tests.Infrastructure;

namespace McpTasks.AuthenticatedSample.Tests;

/// <summary>Cases that need a serving process with another setting.</summary>
[Trait("Category", "AuthSample")]
public sealed class SeparateProcessTests(AuthSampleHost host)
{
    [Fact]
    [Trait("Req", "REF-028")]
    public async Task Serve_DevelopmentWithoutKeyVault_LogsNoUnprotectedKeyRingWarning()
    {
        var (process, baseUri) = await host.StartServingAsync(env => env["ASPNETCORE_ENVIRONMENT"] = "Development");
        using (process)
        {
            using var client = new McpHttp(baseUri);
            // Something was logged by now, so an empty output cannot make this pass.
            Assert.Equal(200, (await client.GetPathAsync("/health/live")).Status);
            Assert.NotEqual(string.Empty, process.Output.Trim());
            Assert.Equal(0, AuthenticationTests.CountWarnings(process.Output));
            Assert.DoesNotContain("at rest", process.Output, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("Req", "REF-017")]
    [Trait("Req", "REF-020")]
    public async Task ClockSkewZero_TokenExpiredTwentySecondsAgo_Is401()
    {
        var (process, baseUri) = await host.StartServingAsync(env => env["Authentication__ClockSkewSeconds"] = "0");
        using (process)
        {
            using var client = new McpHttp(baseUri);

            var expired = await client.SleepAsync(1, host.Issuer.Variant("expired-within-skew", "skew0"));
            var valid = await client.SleepAsync(1, host.Issuer.For("skew0"));

            Assert.Equal(401, expired.Status);
            Assert.Equal(200, valid.Status);
        }
    }

    [Fact]
    [Trait("Req", "REF-017")]
    [Trait("Req", "REF-020")]
    public async Task ClockSkew600_TokenExpiredFiveMinutesAgo_IsAccepted()
    {
        var (process, baseUri) = await host.StartServingAsync(env => env["Authentication__ClockSkewSeconds"] = "600");
        using (process)
        {
            using var client = new McpHttp(baseUri);

            var reply = await client.SleepAsync(1, host.Issuer.Variant("expired-beyond-skew", "skew600"));

            Assert.Equal(200, reply.Status);
        }
    }

    [Fact]
    [Trait("Req", "REF-017")]
    public async Task NoAllowedOrigins_AnyOrigin_Is403()
    {
        var (process, baseUri) = await host.StartServingAsync();
        using (process)
        {
            using var client = new McpHttp(baseUri);

            var reply = await client.SleepAsync(
                1, host.Issuer.For("o"), new Dictionary<string, string> { ["Origin"] = AuthSampleHost.AllowedOrigin });

            Assert.Equal(403, reply.Status);
        }
    }
}
