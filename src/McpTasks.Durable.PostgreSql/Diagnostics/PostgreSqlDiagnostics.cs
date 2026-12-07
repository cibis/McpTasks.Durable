using McpTasks.Durable.Storage.Contracts;
using Npgsql;

namespace McpTasks.Durable.PostgreSql.Diagnostics;

/// <summary>Reads the numbers that show whether vacuum keeps pace with the queue.</summary>
/// <remarks>PG-008, STO-033</remarks>
internal static class PostgreSqlDiagnostics
{
    // The age comes from a function of the schema owner: the application role may not read the
    // transaction start of other roles' sessions.
    private const string Sql = """
        SELECT pg_catalog.pg_stat_get_dead_tuples('mcptasks.active_tasks'::regclass),
               mcptasks.oldest_xact_age_seconds()
        """;

    /// <summary>
    /// The dead-row count of <c>active_tasks</c> and the age of the oldest open transaction in the
    /// cluster, not counting the one that asks.
    /// </summary>
    /// <remarks>PG-008, STO-033</remarks>
    public static async Task<StorageDiagnostics> ReadAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        var command = new NpgsqlCommand(Sql, connection);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                // No FROM clause: always one row.
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                return new StorageDiagnostics(
                    CleanupDebt: reader.GetInt64(0),
                    OldestTransactionAge: reader.IsDBNull(1)
                        ? null
                        : TimeSpan.FromSeconds(Math.Max(0, reader.GetDouble(1))));
            }
        }
    }
}
