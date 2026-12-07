using Npgsql;

namespace McpTasks.Durable.PostgreSql.Tests;

/// <summary>Plain SQL against a test database, to arrange rows and to look at what a statement left.</summary>
internal static class Probe
{
    public static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    public static async Task<int> ExecuteAsync(
        this NpgsqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        return await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The first column of the first row; the default of <typeparamref name="T"/> when null or no row.</summary>
    public static async Task<T?> ScalarAsync<T>(
        this NpgsqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        if (!await reader.ReadAsync(TestContext.Current.CancellationToken) || reader.IsDBNull(0))
        {
            return default;
        }

        return reader.GetFieldValue<T>(0);
    }

    /// <summary>Every row, its columns joined by <c>|</c>; a null column is empty.</summary>
    public static async Task<IReadOnlyList<string>> RowsAsync(
        this NpgsqlConnection connection, string sql, params object?[] values)
    {
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<string>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            var columns = new string[reader.FieldCount];
            for (var i = 0; i < columns.Length; i++)
            {
                columns[i] = reader.IsDBNull(i)
                    ? string.Empty
                    : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
            }

            rows.Add(string.Join('|', columns));
        }

        return rows;
    }

    /// <summary>Waits, with a deadline, until the query returns true.</summary>
    public static async Task WaitUntilAsync(
        this NpgsqlConnection connection, string sql, params object?[] values)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (!await connection.ScalarAsync<bool>(sql, values))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    /// <summary>Waits until another session of this database waits for a lock.</summary>
    public static Task WaitForLockWaiterAsync(this NpgsqlConnection connection) =>
        connection.WaitUntilAsync(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity " +
            "WHERE datname = current_database() AND wait_event_type = 'Lock')");

    /// <summary>A command whose parameters are positional: <c>$1</c>, <c>$2</c>, …</summary>
    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, object?[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        return command;
    }
}
