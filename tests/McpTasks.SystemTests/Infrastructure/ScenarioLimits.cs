namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// Numbers a scenario takes from the target, so that the environment's limits do not decide a result. On Azure the
/// system database is an S1 (90 concurrent requests/workers): the tests are scaled down to fit it, the tier is not
/// raised. Compose runs the larger numbers.
/// </summary>
/// <param name="ClaimExtraInstances">CH-15: instances beyond app1 and app2.</param>
/// <param name="ClaimTasks">CH-15: tasks created.</param>
/// <param name="ClaimCreateConcurrency">CH-15: concurrent tools/call per creating stream (two streams).</param>
/// <param name="ClaimSlots">CH-15: <c>Tasks__MaxConcurrentTasks</c>, or <see langword="null"/> for the sample's default.</param>
/// <param name="BacklogSeedConcurrency">LT-L3: parallel seeding calls.</param>
/// <param name="BacklogSeed">LT-L3: tasks seeded as the backlog.</param>
/// <param name="BacklogSlots">LT-L3: <c>Tasks__MaxConcurrentTasks</c> per instance (the slots held by long tasks; the drain scales with it).</param>
/// <param name="CountsReplicasBehindAddress">Whether the two addresses are one load-balanced URL (per-instance limits then multiply).</param>
public sealed record ScenarioLimits(
    int ClaimExtraInstances,
    int ClaimTasks,
    int ClaimCreateConcurrency,
    int? ClaimSlots,
    int BacklogSeedConcurrency,
    int BacklogSeed,
    int BacklogSlots,
    bool CountsReplicasBehindAddress)
{
    /// <summary>The Compose numbers: six instances, 6000 tasks, 64 callers per stream; LT-L3 seeds 18 000 with 10 slots.</summary>
    public static ScenarioLimits Compose { get; } = new(4, 6000, 64, null, 32, 18_000, 10, false);

    /// <summary>
    /// Azure S1, at most 90 concurrent requests. CH-15 (500 tasks; the task count does not change the concurrency): 3 instances x (8 slots + about 4 loops: claim,
    /// heartbeat, stats, reaper) = 36, plus 2 streams x 8 callers = 16, plus the harness's reads (1-2): about 54,
    /// 40 % under 90.
    /// LT-L3: 16 seeding callers + 2 instances x (6 slots + 4 loops) = 20 + pollers (about 900 reads/s of a few
    /// milliseconds: under 10 concurrent): about 46.
    /// LT-L3 backlog (15 000 seeded, the cap; the precondition is at least 10 000 queued at the end of the window):
    /// the drain is 7.4 tasks/s with 2 x 10 slots = 0.37 tasks/s per slot. With 2 x 6 slots: 12 x 0.37 = 4.4/s.
    /// Time to the window's end: seeding 15 000 / 50 per second = 300 s, warm-up 120 s (PRO-017), window 300 s = 720 s.
    /// Drained: 4.4 x 720 = 3 200; left: 15 000 - 3 200 = 11 800, 1 800 above 10 000 (margin required: 1 000).
    /// (10 slots would leave 15 000 - 7.4 x 720 = 9 700, short.)
    /// </summary>
    public static ScenarioLimits Azure { get; } = new(1, 500, 8, 8, 16, 15_000, 6, true);

    public static ScenarioLimits For(SystemTarget target) => target is AzureTarget ? Azure : Compose;

    /// <summary>CH-15: instances running (app1, app2 and the extra ones).</summary>
    public int ClaimInstances => 2 + ClaimExtraInstances;

    /// <summary>
    /// The factor on the per-instance rate-limit allowance (PRO-011): the number of instances a call to one address
    /// can land on. Compose: each address is one instance, 1. Azure: both addresses are the ingress URL, so the
    /// replica count.
    /// </summary>
    public int RateLimitFactor(int replicas) => CountsReplicasBehindAddress ? Math.Max(1, replicas) : 1;

    /// <summary>How the CH-15 run differs from the matrix, for the report; empty on Compose.</summary>
    public string ClaimNote() =>
        CountsReplicasBehindAddress
            ? $"The Azure run uses {ClaimInstances} instances (matrix: 6), {ClaimTasks} tasks and {ClaimCreateConcurrency} callers per stream because of the " +
              "database tier (S1: 90 concurrent requests)."
            : string.Empty;

    /// <summary>How the LT-L3 run differs from the matrix, for the report; empty on Compose.</summary>
    public string BacklogNote() =>
        CountsReplicasBehindAddress
            ? $"The Azure run seeds {BacklogSeed} tasks and gives each instance {BacklogSlots} slots (not 10) because of the database tier " +
              "(S1: 90 concurrent requests): fewer slots drain the backlog slower, so at least 10 000 stay queued."
            : string.Empty;
}
