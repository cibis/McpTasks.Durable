using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer.Connections;

/// <summary>
/// The connection string of each plane, and of applying the schema, derived from the configured one.
/// SqlClient pools by connection string, so each pooled plane has its own pool.
/// </summary>
/// <remarks>STO-032, STO-046, SQL-006, SQL-007, SQL-008, SQL-013, SQL-014</remarks>
internal sealed class SqlServerConnectionStrings
{
    private const string DefaultApplicationName = "McpTasks";
    private const int ApplicationNameLength = 128;
    private const string ApplicationNameKeyword = "Application Name";
    private const string ConnectTimeoutKeyword = "Connect Timeout";
    private const string ConnectRetryCountKeyword = "ConnectRetryCount";

    // Added to the control statement timeout to give the default connect timeout of a control plane.
    private const int ConnectMarginSeconds = 3;

    /// <summary>Derives the connection strings. Does not connect.</summary>
    /// <exception cref="ArgumentException">The connection string is not valid.</exception>
    /// <remarks>STO-032, SQL-012</remarks>
    public SqlServerConnectionStrings(string connectionString, DurableTasksOptions options)
    {
        Data = Main(connectionString, options);
        Heartbeat = Control(connectionString, options, ConnectionPlane.Heartbeat, "heartbeat");
        InstanceLoop = Control(connectionString, options, ConnectionPlane.InstanceLoop, "instance-loop");
        Leader = Control(connectionString, options, ConnectionPlane.Leader, "leader");
        Schema = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
    }

    /// <summary>The main pool.</summary>
    /// <remarks>SQL-008</remarks>
    public string Data { get; }

    /// <summary>The heartbeat connection, not pooled.</summary>
    /// <remarks>STO-032, SQL-007</remarks>
    public string Heartbeat { get; }

    /// <summary>The instance loop's connection.</summary>
    /// <remarks>SQL-007, SQL-013</remarks>
    public string InstanceLoop { get; }

    /// <summary>The leader's connection.</summary>
    /// <remarks>SQL-007, SQL-013</remarks>
    public string Leader { get; }

    /// <summary>The configured connection string, not pooled, for applying the schema.</summary>
    /// <remarks>STO-036</remarks>
    public string Schema { get; }

    /// <summary>The connection string of <paramref name="plane"/>.</summary>
    /// <remarks>STO-032</remarks>
    public string For(ConnectionPlane plane) => plane switch
    {
        ConnectionPlane.Data => Data,
        ConnectionPlane.Heartbeat => Heartbeat,
        ConnectionPlane.InstanceLoop => InstanceLoop,
        ConnectionPlane.Leader => Leader,
        _ => throw new ArgumentOutOfRangeException(nameof(plane), plane, null),
    };

    private static string Main(string connectionString, DurableTasksOptions options)
    {
        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            Pooling = true,
            CommandTimeout = WholeSeconds(StatementTimeouts.For(ConnectionPlane.Data, options)),
        };

        // The minimum goes first: SqlClient refuses a minimum above the maximum.
        builder.MinPoolSize = Math.Min(builder.MinPoolSize, options.MainPoolMax);
        builder.MaxPoolSize = options.MainPoolMax;
        return builder.ConnectionString;
    }

    private static string Control(
        string connectionString,
        DurableTasksOptions options,
        ConnectionPlane plane,
        string name)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        var seconds = WholeSeconds(StatementTimeouts.For(plane, options));

        // SQL Server has no statement timeout of its own: the command timeout is the limit, so it
        // always comes from the option. The other client-side settings stay the user's if named.
        builder.CommandTimeout = seconds;
        if (!builder.ShouldSerialize(ConnectTimeoutKeyword))
        {
            builder.ConnectTimeout = seconds + ConnectMarginSeconds;
        }

        if (!builder.ShouldSerialize(ConnectRetryCountKeyword))
        {
            builder.ConnectRetryCount = 0;
        }

        var suffix = $" (mcptasks-{name})";
        var application = builder.ShouldSerialize(ApplicationNameKeyword)
            ? builder.ApplicationName
            : DefaultApplicationName;
        builder.ApplicationName =
            application[..Math.Min(application.Length, ApplicationNameLength - suffix.Length)] + suffix;

        builder.MinPoolSize = 0;
        if (plane == ConnectionPlane.Heartbeat)
        {
            builder.Pooling = false;
        }
        else
        {
            builder.Pooling = true;
            builder.MaxPoolSize = 1;

            // A failed open must not make the pool refuse the next attempts for a while.
            builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
        }

        return builder.ConnectionString;
    }

    // SqlClient takes whole seconds, and 0 means no limit.
    private static int WholeSeconds(TimeSpan timeout) =>
        (int)Math.Clamp(Math.Ceiling(timeout.TotalSeconds), 1, int.MaxValue - ConnectMarginSeconds);
}
