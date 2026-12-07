using System.Globalization;
using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer.Tests;

/// <summary>Plain SQL against a test database, to arrange rows and to look at what a statement left.</summary>
internal static class Probe
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<SqlConnection> OpenAsync(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    public static async Task<int> ExecuteAsync(
        this SqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        return await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>The first column of the first row; the default of <typeparamref name="T"/> when null or no row.</summary>
    public static async Task<T?> ScalarAsync<T>(
        this SqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync(Token);
        if (!await reader.ReadAsync(Token) || reader.IsDBNull(0))
        {
            return default;
        }

        var value = reader.GetValue(0);
        return value is T typed
            ? typed
            : (T)Convert.ChangeType(
                value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }

    /// <summary>Every row, its columns joined by <c>|</c>; a null column is empty.</summary>
    public static async Task<IReadOnlyList<string>> RowsAsync(
        this SqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var rows = new List<string>();
        while (await reader.ReadAsync(Token))
        {
            var columns = new string[reader.FieldCount];
            for (var i = 0; i < columns.Length; i++)
            {
                columns[i] = reader.IsDBNull(i)
                    ? string.Empty
                    : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)!;
            }

            rows.Add(string.Join('|', columns));
        }

        return rows;
    }

    /// <summary>Waits until a session of this database waits for a lock.</summary>
    public static Task WaitForLockWaiterAsync(this SqlConnection connection) =>
        EventuallyAsync(
            async () => await connection.ScalarAsync<int>(
                "SELECT COUNT(*) FROM sys.dm_exec_requests r " +
                "JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id " +
                "WHERE s.is_user_process = 1 AND r.database_id = DB_ID() AND r.wait_type LIKE 'LCK%'") > 0,
            "a statement waiting for a lock");

    /// <summary>A command whose parameters are named <c>@p1</c>, <c>@p2</c>, …</summary>
    private static SqlCommand Command(SqlConnection connection, string sql, object?[] values)
    {
        var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        for (var i = 0; i < values.Length; i++)
        {
            command.Parameters.AddWithValue($"@p{i + 1}", values[i] ?? DBNull.Value);
        }

        return command;
    }
}
