using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.PostgreSql;

/// <summary>Selects PostgreSQL as the database of durable tasks.</summary>
/// <remarks>HST-004, PG-010</remarks>
public static class PostgreSqlDurableTasksOptionsExtensions
{
    /// <summary>Stores tasks in PostgreSQL 14 or later. The last provider selected wins.</summary>
    /// <param name="options">The durable task options.</param>
    /// <param name="connectionString">
    /// The Npgsql connection string. The server logs in as the role <c>mcptasks_app</c>; the
    /// <c>migrate</c> command needs a login that may create the schema and the role. The control
    /// connections use it too, so it must reach PostgreSQL directly; behind PgBouncer use the overload
    /// that takes a second, direct connection string. The control connections set <c>Timeout</c>,
    /// <c>Command Timeout</c> and <c>Cancellation Timeout</c> from
    /// <see cref="DurableTasksOptions.ControlStatementTimeout"/> unless the string names them.
    /// </param>
    /// <returns><paramref name="options"/>.</returns>
    /// <remarks>HST-004, PG-010</remarks>
    public static DurableTasksOptions UsePostgreSql(this DurableTasksOptions options, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return Select(options, connectionString, controlConnectionString: null);
    }

    /// <summary>
    /// Stores tasks in PostgreSQL 14 or later, with the control connections (heartbeat, instance loop,
    /// leader) on their own connection string. The last provider selected wins.
    /// </summary>
    /// <param name="options">The durable task options.</param>
    /// <param name="connectionString">
    /// The Npgsql connection string of the main pool, which may go through PgBouncer in transaction
    /// mode. The <c>migrate</c> command uses this one.
    /// </param>
    /// <param name="controlConnectionString">
    /// The Npgsql connection string of the control connections. It must reach PostgreSQL directly and
    /// log in as <c>mcptasks_app</c>. The control connections set <c>Timeout</c>,
    /// <c>Command Timeout</c> and <c>Cancellation Timeout</c> from
    /// <see cref="DurableTasksOptions.ControlStatementTimeout"/> unless this string names them.
    /// </param>
    /// <returns><paramref name="options"/>.</returns>
    /// <remarks>HST-004, PG-007, PG-010</remarks>
    public static DurableTasksOptions UsePostgreSql(
        this DurableTasksOptions options,
        string connectionString,
        string controlConnectionString)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlConnectionString);

        return Select(options, connectionString, controlConnectionString);
    }

    private static DurableTasksOptions Select(
        DurableTasksOptions options,
        string connectionString,
        string? controlConnectionString)
    {
        options.StorageProviderFactory = services => new PostgreSqlStorageProvider(
            connectionString,
            controlConnectionString,
            services.GetRequiredService<IOptions<DurableTasksOptions>>().Value);

        return options;
    }
}
