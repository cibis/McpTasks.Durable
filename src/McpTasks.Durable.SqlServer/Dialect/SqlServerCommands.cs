using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;

namespace McpTasks.Durable.SqlServer.Dialect;

/// <summary>Builds the dialect's commands and binds their parameters.</summary>
/// <remarks>
/// SQL-002. Text parameters have the column's length, so that comparisons seek the index and plans
/// are reused; a longer value is never cut to fit.
/// </remarks>
internal static class SqlServerCommands
{
    // The longest nvarchar length that is not nvarchar(max).
    private const int LongestSizedText = 4000;

    // How long a cancelled statement may take to end: as long as SqlClient waits for the answer to
    // the cancel request after a command timeout.
    private static readonly TimeSpan CancelLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A command on <paramref name="connection"/>, with the connection's command timeout.
    /// </summary>
    public static SqlCommand Create(DbConnection connection, string sql)
    {
        var command = (SqlCommand)connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    public static void AddGuid(this SqlCommand command, string name, Guid value) =>
        command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = value;

    public static void AddInt(this SqlCommand command, string name, int value) =>
        command.Parameters.Add(name, SqlDbType.Int).Value = value;

    /// <summary>A text parameter; <paramref name="columnLength"/> -1 for <c>nvarchar(max)</c>.</summary>
    public static void AddText(this SqlCommand command, string name, string? value, int columnLength)
    {
        var length = value?.Length ?? 0;
        var size = columnLength < 0 || length > LongestSizedText ? -1
            : length > columnLength ? LongestSizedText
            : columnLength;
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;
    }

    /// <summary>
    /// The table parameter of the tool names of a claim: each name with the <c>.</c> the claim
    /// compares it with. A name longer than the column matches no task and is left out, never cut.
    /// </summary>
    /// <remarks>SQL-002, SQL-015</remarks>
    public static void AddToolNames(
        this SqlCommand command,
        string name,
        IEnumerable<string> toolNames,
        int columnLength)
    {
        var column = new SqlMetaData("tool_key", SqlDbType.NVarChar, columnLength + 1);
        var rows = toolNames
            .Where(tool => tool.Length <= columnLength)
            .Distinct(StringComparer.Ordinal)
            .Select(tool =>
            {
                var row = new SqlDataRecord(column);
                row.SetString(0, tool + ".");
                return row;
            })
            .ToList();
        var parameter = command.Parameters.Add(name, SqlDbType.Structured);
        parameter.TypeName = "mcptasks.tool_names";

        // SqlClient sends an empty table as no value; it refuses an empty list.
        parameter.Value = rows.Count == 0 ? null : rows;
    }

    public static void AddBytes(this SqlCommand command, string name, ReadOnlyMemory<byte>? value) =>
        command.Parameters.Add(name, SqlDbType.VarBinary, -1).Value =
            value is { } bytes ? bytes.ToArray() : DBNull.Value;

    /// <summary>
    /// A duration as two parameters, <c>{name}_s</c> and <c>{name}_us</c>, for
    /// <see cref="After"/>: <c>DATEADD</c> takes 32-bit numbers only.
    /// </summary>
    public static void AddDuration(this SqlCommand command, string name, TimeSpan value)
    {
        command.AddInt(name + "_s", checked((int)(value.Ticks / TimeSpan.TicksPerSecond)));
        command.AddInt(
            name + "_us",
            (int)(value.Ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond));
    }

    /// <summary>The SQL for <paramref name="time"/> plus a duration bound by <see cref="AddDuration"/>.</summary>
    public static string After(string time, string name) =>
        $"DATEADD(second, {name}_s, DATEADD(microsecond, {name}_us, {time}))";

    /// <summary>
    /// The SQL for the microseconds from <paramref name="from"/> to <paramref name="to"/>, never
    /// negative; NULL when either is NULL.
    /// </summary>
    public static string ElapsedMicroseconds(string from, string to) =>
        $"CASE WHEN {to} > {from} THEN DATEDIFF_BIG(microsecond, {from}, {to}) "
        + $"WHEN {to} <= {from} THEN CAST(0 AS bigint) END";

    /// <summary>A time column: <c>datetime2</c> holding UTC, which SqlClient returns without a kind.</summary>
    public static DateTimeOffset GetUtcTime(this SqlDataReader reader, int ordinal) =>
        new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));

    public static TimeSpan? GetMicroseconds(this SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : TimeSpan.FromTicks(reader.GetInt64(ordinal) * TimeSpan.TicksPerMicrosecond);

    public static TimeSpan? GetMilliseconds(this SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : TimeSpan.FromTicks(reader.GetInt64(ordinal) * TimeSpan.TicksPerMillisecond);

    /// <summary>
    /// Runs a statement of <paramref name="connection"/> so that a cancellation always ends it and
    /// is reported as <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <remarks>
    /// STO-046, SQL-014. Once a command is cancelled, SqlClient waits for the server to confirm it,
    /// and its command timeout no longer applies: against a server that does not answer the call
    /// never ends. So the connection is closed when a cancelled statement has not ended in
    /// <see cref="CancelLimit"/>. SqlClient also reports a cancelled command as a
    /// <see cref="SqlException"/>.
    /// </remarks>
    public static async Task<T> CancellableAsync<T>(
        DbConnection connection,
        Func<Task<T>> statement,
        CancellationToken cancellationToken)
    {
        using var ended = new CancellationTokenSource();
        var endedToken = ended.Token;
        var registration = cancellationToken.Register(() => _ = CloseUnlessEndedAsync(connection, endedToken));
        try
        {
            return await statement().ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is SqlException or InvalidOperationException && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The statement was cancelled.", exception, cancellationToken);
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
            await ended.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task CloseUnlessEndedAsync(DbConnection connection, CancellationToken ended)
    {
        await Task.Delay(CancelLimit, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!ended.IsCancellationRequested)
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }
}
