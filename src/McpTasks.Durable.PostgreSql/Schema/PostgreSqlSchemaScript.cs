namespace McpTasks.Durable.PostgreSql.Schema;

/// <summary>One embedded schema script.</summary>
/// <param name="Version">The schema version the script brings the database to.</param>
/// <param name="Name">The file name.</param>
/// <param name="Sql">The idempotent script text.</param>
/// <remarks>PG-009</remarks>
internal sealed record PostgreSqlSchemaScript(int Version, string Name, string Sql);
