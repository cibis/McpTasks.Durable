using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer.Schema;

/// <summary>Applies the schema for the <c>migrate</c> command.</summary>
/// <remarks>STO-036, SQL-003, SQL-011</remarks>
internal static class SqlServerSchemaRunner
{
    // How long to keep trying to change a database option while other sessions use the database.
    private static readonly TimeSpan DatabaseInUseLimit = TimeSpan.FromSeconds(30);

    // How often in a row a refused connection is tried again, waiting this much longer each time:
    // about 8 s in all. Few attempts, so that a wrong password does not lock the login out.
    private const int RefusedOpenRetries = 5;

    private static readonly TimeSpan RefusedOpenDelay = TimeSpan.FromMilliseconds(500);

    private const string TryLockSql =
        """
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock
            @Resource = N'mcptasks:schema', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0;
        SELECT @result;
        """;

    private const string ReadOptionsSql =
        """
        SELECT is_read_committed_snapshot_on, is_accelerated_database_recovery_on
        FROM sys.databases
        WHERE database_id = DB_ID();
        """;

    private const string EnableSnapshotSql =
        "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT;";

    private const string EnableRecoverySql =
        "ALTER DATABASE CURRENT SET ACCELERATED_DATABASE_RECOVERY = ON WITH NO_WAIT;";

    /// <summary>
    /// Sets the database options outside a transaction, then runs every script in one transaction,
    /// unless the database has a newer version. Applies to one database take turns.
    /// </summary>
    /// <param name="connectionString">The configured connection string, with pooling off.</param>
    /// <param name="cancellationToken">Stops the apply.</param>
    /// <remarks>STO-036</remarks>
    public static async Task ApplyAsync(string connectionString, CancellationToken cancellationToken)
    {
        Stopwatch? inUse = null;
        var refused = 0;
        while (true)
        {
            // A new connection per attempt, and none while waiting: changing a database option
            // needs the database to itself, which a waiting applier must not prevent.
            var connection = new SqlConnection(connectionString);
            await using (connection.ConfigureAwait(false))
            {
                try
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (SqlException exception) when (refused < RefusedOpenRetries && IsRefusedOpen(exception))
                {
                    refused++;
                    await Task.Delay(RefusedOpenDelay * refused, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                refused = 0;
                if (await ScalarAsync(connection, TryLockSql, cancellationToken).ConfigureAwait(false) >= 0)
                {
                    var version = await SqlServerSchema.ReadVersionAsync(connection, cancellationToken)
                        .ConfigureAwait(false);
                    if (version > SqlServerSchema.ExpectedVersion)
                    {
                        return;
                    }

                    try
                    {
                        await SetDatabaseOptionsAsync(connection, cancellationToken).ConfigureAwait(false);
                        await RunScriptsAsync(connection, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (SqlException exception) when (IsDatabaseInUse(exception))
                    {
                        inUse ??= Stopwatch.StartNew();
                        if (inUse.Elapsed > DatabaseInUseLimit)
                        {
                            throw new InvalidOperationException(
                                "READ_COMMITTED_SNAPSHOT or ACCELERATED_DATABASE_RECOVERY is off and could not "
                                + "be turned on because other sessions use the database. Close them and run "
                                + "migrate again, or set the options with ALTER DATABASE.",
                                exception);
                        }
                    }
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(200, 1_000)), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // While another applier changes an option, the server can refuse a new connection to the
    // database: 18456 "Login failed" (its log says "Infrastructure error"), 4060 "Cannot open
    // database", 952 "Database is in transition". The client cannot tell the first from a wrong
    // password.
    private static bool IsRefusedOpen(SqlException exception) =>
        exception.Errors.Cast<SqlError>().Any(error => error.Number is 18456 or 4060 or 952);

    // 5070: "Database state cannot be changed while other users are using the database". 5061: the
    // database could not be locked. 1222: lock request time out.
    private static bool IsDatabaseInUse(SqlException exception) =>
        exception.Errors.Cast<SqlError>().Any(error => error.Number is 5070 or 5061 or 1222);

    private static async Task SetDatabaseOptionsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        bool snapshot;
        bool recovery;
        var command = Command(connection, ReadOptionsSql);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The current database is not visible in sys.databases.");
                }

                snapshot = reader.GetBoolean(0);
                recovery = reader.GetBoolean(1);
            }
        }

        if (!snapshot)
        {
            await ExecuteAsync(connection, EnableSnapshotSql, null, cancellationToken).ConfigureAwait(false);
        }

        if (!recovery)
        {
            await ExecuteAsync(connection, EnableRecoverySql, null, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RunScriptsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            await ExecuteAsync(connection, "SET XACT_ABORT ON;", transaction, cancellationToken)
                .ConfigureAwait(false);
            foreach (var script in SqlServerSchema.Scripts)
            {
                await ExecuteAsync(connection, script.Sql, transaction, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // No command timeout: applying the schema is not limited by the planes' statement timeouts.
    private static SqlCommand Command(SqlConnection connection, string sql, SqlTransaction? transaction = null) =>
        new(sql, connection, transaction) { CommandTimeout = 0 };

    private static async Task ExecuteAsync(
        SqlConnection connection,
        string sql,
        SqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var command = Command(connection, sql, transaction);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> ScalarAsync(
        SqlConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        var command = Command(connection, sql);
        await using (command.ConfigureAwait(false))
        {
            return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
    }
}
