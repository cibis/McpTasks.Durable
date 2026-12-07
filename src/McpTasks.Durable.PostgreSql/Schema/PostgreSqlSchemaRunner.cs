using System.Globalization;
using McpTasks.Durable.PostgreSql.Connections;
using Npgsql;
using NpgsqlTypes;

namespace McpTasks.Durable.PostgreSql.Schema;

/// <summary>Applies the embedded scripts to a database.</summary>
/// <remarks>PG-009, STO-036</remarks>
internal static class PostgreSqlSchemaRunner
{
    // "McpTasks" in ASCII. Every version of the package must use this key: it is what keeps two
    // applies, also of different versions, from running at the same time.
    private const long ApplyLockKey = 0x4D63705461736B73;

    private const string LockSql = "SELECT pg_advisory_xact_lock(@key)";

    private const string VersionExistsSql =
        "SELECT to_regprocedure('mcptasks.schema_version()') IS NOT NULL";

    /// <summary>
    /// In one transaction on its own unpooled connection: waits for any other apply, leaves a
    /// database with a newer version unchanged, otherwise runs <paramref name="scripts"/> in order and
    /// sets the application role's <c>statement_timeout</c> to
    /// <paramref name="dataStatementTimeout"/>. No client-side command timeout: the cancellation token
    /// is the limit.
    /// </summary>
    /// <remarks>PG-005, PG-009, STO-036</remarks>
    public static async Task ApplyAsync(
        string connectionString,
        IReadOnlyList<PostgreSqlSchemaScript> scripts,
        TimeSpan dataStatementTimeout,
        CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            // Read committed, so the version read after the lock sees what the previous holder did.
            // Disposing an uncommitted transaction rolls it back.
            var transaction = await connection
                .BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var lockCommand = CreateCommand(connection, transaction, LockSql);
                await using (lockCommand.ConfigureAwait(false))
                {
                    lockCommand.Parameters.AddWithValue("key", NpgsqlDbType.Bigint, ApplyLockKey);
                    await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var version = await ReadVersionAsync(connection, transaction, cancellationToken)
                    .ConfigureAwait(false);
                if (version > scripts[^1].Version)
                {
                    return;
                }

                foreach (var script in scripts)
                {
                    await ExecuteAsync(connection, transaction, script.Sql, cancellationToken)
                        .ConfigureAwait(false);
                }

                // After the scripts, which set the default. A utility statement takes no parameters;
                // the value is a number.
                var milliseconds = PostgreSqlConnectionStrings.ToMilliseconds(dataStatementTimeout);
                await ExecuteAsync(
                        connection,
                        transaction,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"ALTER ROLE mcptasks_app SET statement_timeout = {milliseconds}"),
                        cancellationToken)
                    .ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static NpgsqlCommand CreateCommand(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql) =>
        new(sql, connection, transaction) { CommandTimeout = 0 };

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, transaction, sql);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Null when the database has no schema version yet.
    private static async Task<int?> ReadVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var existsCommand = CreateCommand(connection, transaction, VersionExistsSql);
        await using (existsCommand.ConfigureAwait(false))
        {
            // An error would abort the transaction, so ask before calling the function.
            if (await existsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return null;
            }
        }

        var versionCommand = CreateCommand(connection, transaction, PostgreSqlSchema.VersionSql);
        await using (versionCommand.ConfigureAwait(false))
        {
            return (int?)await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
