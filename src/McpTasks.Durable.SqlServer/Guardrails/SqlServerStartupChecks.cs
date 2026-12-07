using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer.Guardrails;

/// <summary>
/// The startup checks: the database options, and that the move's <c>OUTPUT ... INTO</c> target is
/// allowed to be one. Nothing about the schema version: a table that is not there is not a finding.
/// </summary>
/// <remarks>STO-033, STO-037, SQL-003, SQL-004</remarks>
internal static class SqlServerStartupChecks
{
    // One row per failed check: its kind and the name of the offending object.
    private const string Sql =
        """
        DECLARE @finished int = OBJECT_ID(N'mcptasks.finished_tasks', N'U');

        SELECT N'snapshot' AS kind, CAST(NULL AS sysname) AS name
        FROM sys.databases WHERE database_id = DB_ID() AND is_read_committed_snapshot_on = 0
        UNION ALL
        SELECT N'recovery', NULL
        FROM sys.databases WHERE database_id = DB_ID() AND is_accelerated_database_recovery_on = 0
        UNION ALL
        SELECT N'foreign key', name
        FROM sys.foreign_keys WHERE parent_object_id = @finished OR referenced_object_id = @finished
        UNION ALL
        -- A key from a table this login cannot see is not listed above, but the table knows it.
        SELECT N'referencing', NULL
        WHERE OBJECTPROPERTY(@finished, 'TableHasForeignRef') = 1
          AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE referenced_object_id = @finished)
        UNION ALL
        SELECT N'trigger', name FROM sys.triggers WHERE parent_id = @finished
        UNION ALL
        SELECT N'CHECK constraint', name FROM sys.check_constraints WHERE parent_object_id = @finished;
        """;

    /// <summary>The failed checks, on an open connection.</summary>
    /// <remarks>SQL-003, SQL-004</remarks>
    public static async Task<IReadOnlyList<StartupCheckFinding>> RunAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var findings = new List<StartupCheckFinding>();
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = Sql;
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    findings.Add(Finding(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
                }
            }
        }

        return findings;
    }

    private static StartupCheckFinding Finding(string kind, string? name) => kind switch
    {
        "snapshot" => new(
            StartupCheckSeverity.Error,
            "READ_COMMITTED_SNAPSHOT is off, so reads wait for tasks that are being moved. Run migrate with no "
            + "other session using the database, or ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON."),
        "recovery" => new(
            StartupCheckSeverity.Warning,
            "ACCELERATED_DATABASE_RECOVERY is off, so recovery after a failover takes longer. Run migrate, or "
            + "ALTER DATABASE CURRENT SET ACCELERATED_DATABASE_RECOVERY = ON."),
        "referencing" => TargetNotAllowed("is referenced by a foreign key of a table this login cannot see"),
        _ => TargetNotAllowed($"has the {kind} '{name}'"),
    };

    private static StartupCheckFinding TargetNotAllowed(string what) => new(
        StartupCheckSeverity.Error,
        $"mcptasks.finished_tasks {what}. Drop it: ending a task writes the table with OUTPUT ... INTO, which "
        + "allows no foreign key, trigger or CHECK constraint on its target.");
}
