namespace McpTasks.Durable.SqlServer.Schema;

/// <summary>One embedded schema script.</summary>
/// <param name="Version">The schema version the script leads to, from its file name.</param>
/// <param name="Name">The file name.</param>
/// <param name="Sql">The script, one T-SQL batch.</param>
/// <remarks>STO-006, SQL-011</remarks>
internal sealed record SqlServerSchemaScript(int Version, string Name, string Sql);
