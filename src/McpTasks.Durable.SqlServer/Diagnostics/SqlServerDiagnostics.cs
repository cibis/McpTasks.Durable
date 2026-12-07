using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer.Diagnostics;

/// <summary>
/// The version store size of this database and the age of the oldest open transaction on the
/// instance, either of which shows that row versions are not being cleaned up.
/// </summary>
/// <remarks>
/// STO-033, SQL-010. The login needs <c>VIEW SERVER STATE</c> (Azure SQL Database:
/// <c>VIEW DATABASE STATE</c>).
/// </remarks>
internal static class SqlServerDiagnostics
{
    // With accelerated database recovery the row versions are kept in the database itself,
    // otherwise in tempdb. The transaction's begin time is the server's local time, like
    // SYSDATETIME().
    private const string Sql =
        """
        SET NOCOUNT ON;
        DECLARE @version_store bigint;
        IF (SELECT is_accelerated_database_recovery_on FROM sys.databases WHERE database_id = DB_ID()) = 1
            SELECT @version_store = SUM(persistent_version_store_size_kb)
            FROM sys.dm_tran_persistent_version_store_stats
            WHERE database_id = DB_ID();
        ELSE
            SELECT @version_store = SUM(reserved_space_kb)
            FROM sys.dm_tran_version_store_space_usage
            WHERE database_id = DB_ID();

        DECLARE @oldest bigint = (
            SELECT MAX(age)
            FROM (
                SELECT DATEDIFF_BIG(microsecond, a.transaction_begin_time, SYSDATETIME()) AS age
                FROM sys.dm_tran_session_transactions AS t
                JOIN sys.dm_tran_active_transactions AS a ON a.transaction_id = t.transaction_id
                JOIN sys.dm_exec_sessions AS s ON s.session_id = t.session_id
                WHERE s.is_user_process = 1 AND t.session_id <> @@SPID
                UNION ALL
                -- Statements and snapshot transactions that read row versions.
                SELECT v.elapsed_time_seconds * CAST(1000000 AS bigint)
                FROM sys.dm_tran_active_snapshot_database_transactions AS v
                JOIN sys.dm_exec_sessions AS s ON s.session_id = v.session_id
                WHERE s.is_user_process = 1 AND v.session_id <> @@SPID
            ) AS open_transactions);

        SELECT COALESCE(@version_store, 0) * 1024, CASE WHEN @oldest < 0 THEN 0 ELSE @oldest END;
        """;

    /// <summary>Reads the two numbers on an open connection.</summary>
    /// <remarks>SQL-010</remarks>
    public static async Task<StorageDiagnostics> ReadAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = Sql;
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                return new StorageDiagnostics(
                    reader.GetInt64(0),
                    reader.IsDBNull(1)
                        ? null
                        : TimeSpan.FromTicks(reader.GetInt64(1) * TimeSpan.TicksPerMicrosecond));
            }
        }
    }
}
