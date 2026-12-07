namespace McpTasks.Durable.PostgreSql.Tests.Database;

/// <summary>The provider's requirement behind a test both providers share.</summary>
internal static class Req
{
    /// <summary>What the dialect statements do.</summary>
    public const string Dialect = "PG-002";

    /// <summary>The reaper operations skip locked rows.</summary>
    public const string ReaperLocks = "PG-002";

    /// <summary>What a reaper move stores.</summary>
    public const string ReaperMoves = "PG-012";

    /// <summary>The admission statistics.</summary>
    public const string Statistics = "PG-012";

    /// <summary>The client's limits on a control connection.</summary>
    public const string ControlLimits = "PG-013";
}
