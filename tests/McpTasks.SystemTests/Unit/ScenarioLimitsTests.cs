using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Unit;

/// <summary>The numbers a target gives the scenarios: the Azure S1 database allows 90 concurrent requests.</summary>
[Trait("Category", "Unit")]
[Trait("Req", "CLD-025")]
public sealed class ScenarioLimitsTests
{
    private static readonly AzureSettings Settings =
        new("rg", "app", new Uri("https://app.example.io"), "Server=x;Password=p");

    [Fact]
    public void Compose_KeepsTheMatrixNumbers()
    {
        var limits = new ComposeTarget().Limits;

        Assert.Equal(6, limits.ClaimInstances);
        Assert.Equal(6000, limits.ClaimTasks);
        Assert.Equal(64, limits.ClaimCreateConcurrency);
        Assert.Null(limits.ClaimSlots);
        Assert.Equal(18_000, limits.BacklogSeed);
        Assert.Equal(10, limits.BacklogSlots);
        Assert.Equal(1, limits.RateLimitFactor(2));
        Assert.Equal(string.Empty, limits.ClaimNote());
        Assert.Equal(string.Empty, limits.BacklogNote());
    }

    [Fact]
    public void Azure_CapsTheBacklogAndLeavesTheQueuedPreconditionWithMargin()
    {
        var limits = new AzureTarget(Settings).Limits;

        Assert.Equal(500, limits.ClaimTasks);
        Assert.Equal(15_000, limits.BacklogSeed);
        // Drain of 0.37 tasks/s per slot, 2 instances; seeding at 50/s + 120 s warm-up + 300 s window.
        var seconds = (limits.BacklogSeed / 50.0) + 120 + 300;
        var left = limits.BacklogSeed - (0.37 * 2 * limits.BacklogSlots * seconds);
        Assert.True(left >= 10_000 + 1_000, $"{left:F0} queued at the end");
        // 16 seeding callers + 2 instances x (slots + 4 loops) + about 10 pollers, under 90.
        Assert.True(limits.BacklogSeedConcurrency + (2 * (limits.BacklogSlots + 4)) + 10 <= 60);
        Assert.Contains("slots", limits.BacklogNote(), StringComparison.Ordinal);
    }

    [Fact]
    public void Azure_RunsThreeInstancesAndStaysUnderTheRequestLimit()
    {
        var limits = new AzureTarget(Settings).Limits;

        Assert.Equal(3, limits.ClaimInstances);
        // The replicas the harness asks for are the instances the scenario counts.
        Assert.Equal(limits.ClaimInstances, AzureDeployment.ReplicasFor(
            ["--scale", $"app-extra={limits.ClaimExtraInstances}", "db", "app1", "app2", "app-extra"]));
        // Instances x (slots + 4 loops) + two creating streams, plus 2 harness reads, clearly under 90.
        var concurrent = (limits.ClaimInstances * (limits.ClaimSlots!.Value + 4)) + (2 * limits.ClaimCreateConcurrency) + 2;
        Assert.True(concurrent <= 60, $"{concurrent} concurrent requests");
        Assert.Contains("3 instances", limits.ClaimNote(), StringComparison.Ordinal);
        Assert.Contains("database tier", limits.ClaimNote(), StringComparison.Ordinal);
        Assert.True(limits.BacklogSeedConcurrency <= 16);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(0, 1)]
    public void Azure_RateLimitFactorIsTheReplicaCount(int replicas, int factor) =>
        Assert.Equal(factor, new AzureTarget(Settings).Limits.RateLimitFactor(replicas));

    [Fact]
    public void Compose_RateLimitFactorIsOneForAnyInstanceCount() =>
        Assert.Equal(1, new ComposeTarget().Limits.RateLimitFactor(2));
}
