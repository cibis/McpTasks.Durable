namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>The provider's requirement behind a test both providers share.</summary>
internal static class Req
{
    /// <summary>What the dialect statements do.</summary>
    public const string Dialect = "SQL-002";

    /// <summary>The reaper operations skip locked rows.</summary>
    public const string ReaperLocks = "SQL-009";

    /// <summary>What a reaper move stores.</summary>
    public const string ReaperMoves = "SQL-009";

    /// <summary>The admission statistics.</summary>
    public const string Statistics = "SQL-002";

    /// <summary>The client's limits on a control connection.</summary>
    public const string ControlLimits = "SQL-014";
}
