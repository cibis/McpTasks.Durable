namespace McpTasks.SystemTests.Infrastructure;

/// <summary>The LT-L3 judgement of the queued-task read rate.</summary>
internal static class BacklogReadRate
{
    /// <summary>The matrix limit, in queued-task reads per second.</summary>
    public const double LimitPerSecond = 500;

    /// <summary>
    /// Passes when the mean over the measured window is below the limit. The highest 10-s mean and the per-second
    /// maximum are reported but do not decide (matrix LT-L3).
    /// </summary>
    public static bool Passes(double meanPerSecond) => meanPerSecond < LimitPerSecond;
}
