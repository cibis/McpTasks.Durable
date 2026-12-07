using System.Globalization;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Npgsql;

namespace McpTasks.Durable.PostgreSql.Connections;

/// <summary>Derives the connection string of each plane.</summary>
/// <remarks>PG-005, PG-007, PG-011</remarks>
internal static class PostgreSqlConnectionStrings
{
    // Above the control statement timeout, so that the server cancels a slow statement first.
    private const int CommandMarginSeconds = 1;

    // More room than a statement: an open is a new server process, TLS and authentication.
    private const int ConnectMarginSeconds = 3;

    // Npgsql refuses a longer connect timeout, and a command timeout is given the same ceiling.
    private const int MaxTimeoutSeconds = 1024;

    /// <summary>
    /// Returns the connection string of <paramref name="plane"/>.
    /// <para>
    /// Data: <paramref name="connectionString"/> with a pool of
    /// <see cref="DurableTasksOptions.MainPoolMax"/> (a larger minimum pool size is lowered to it)
    /// and no session reset, and no startup option: its
    /// statement timeout is a setting of the application role, made when the schema is applied,
    /// because PgBouncer in transaction mode does not pass startup options on (PG-006).
    /// </para>
    /// <para>
    /// Control: <paramref name="controlConnectionString"/>, or else
    /// <paramref name="connectionString"/>, with the server-side <c>statement_timeout</c> as a startup
    /// option, so it must connect to PostgreSQL directly. The heartbeat is not pooled; the instance
    /// loop and the leader have one connection each.
    /// </para>
    /// <para>
    /// The control planes also get client-side limits, for a server that no longer answers: see
    /// <see cref="LimitClientWaits"/>.
    /// </para>
    /// </summary>
    /// <remarks>PG-005, PG-006, PG-007, PG-011, PG-013, STO-032</remarks>
    public static string ForPlane(
        string connectionString,
        string? controlConnectionString,
        ConnectionPlane plane,
        DurableTasksOptions options)
    {
        if (plane == ConnectionPlane.Data)
        {
            var data = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Pooling = true,
                MaxPoolSize = options.MainPoolMax,

                // Nothing sets session state, and behind PgBouncer a reset would reach another session.
                NoResetOnClose = true,
            };

            // Npgsql refuses to create a pool whose minimum is above its maximum.
            data.MinPoolSize = Math.Min(data.MinPoolSize, data.MaxPoolSize);

            return data.ConnectionString;
        }

        var builder = new NpgsqlConnectionStringBuilder(controlConnectionString ?? connectionString);
        var statementTimeout = StatementTimeouts.For(plane, options);
        var milliseconds = ToMilliseconds(statementTimeout);
        var option = string.Create(CultureInfo.InvariantCulture, $"-c statement_timeout={milliseconds}");

        // The last setting of a name wins, so ours goes after any the user gave.
        builder.Options = string.IsNullOrEmpty(builder.Options) ? option : $"{builder.Options} {option}";

        LimitClientWaits(builder, statementTimeout);

        if (plane == ConnectionPlane.Heartbeat)
        {
            builder.Pooling = false;
        }
        else
        {
            builder.Pooling = true;
            builder.MinPoolSize = 0;
            builder.MaxPoolSize = 1;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// A <c>statement_timeout</c> value. Rounded up, because zero would switch the timeout off.
    /// </summary>
    /// <remarks>PG-005</remarks>
    public static long ToMilliseconds(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        return (long)Math.Ceiling(timeout.TotalMilliseconds);
    }

    /// <summary>
    /// Bounds how long the client waits on a server that no longer answers, which no server-side
    /// timeout can do. With S the statement timeout rounded up to whole seconds: command timeout
    /// S + 1, connect timeout S + 3, and cancellation timeout -1, so that the client does not wait
    /// for the answer to its cancel request but closes the connection. Npgsql still sends that
    /// request, over a new connection bounded by the connect timeout, up to twice over against a
    /// silent server: a round trip then ends within the command timeout plus two connect timeouts
    /// (13 s by default). A setting the connection string names is kept as it is.
    /// </summary>
    /// <remarks>PG-013, STO-043, CTL-002</remarks>
    private static void LimitClientWaits(NpgsqlConnectionStringBuilder builder, TimeSpan statementTimeout)
    {
        var seconds = (int)Math.Min(Math.Ceiling(statementTimeout.TotalSeconds), MaxTimeoutSeconds);

        // ShouldSerialize: the connection string names the setting, under any spelling Npgsql takes.
        if (!builder.ShouldSerialize("Command Timeout"))
        {
            builder.CommandTimeout = Math.Min(seconds + CommandMarginSeconds, MaxTimeoutSeconds);
        }

        if (!builder.ShouldSerialize("Timeout"))
        {
            builder.Timeout = Math.Min(seconds + ConnectMarginSeconds, MaxTimeoutSeconds);
        }

        if (!builder.ShouldSerialize("Cancellation Timeout"))
        {
            builder.CancellationTimeout = -1;
        }
    }
}
