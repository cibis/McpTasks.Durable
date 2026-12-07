using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.SqlServer;

/// <summary>Selects SQL Server as the database of durable tasks.</summary>
public static class SqlServerDurableTasksOptionsExtensions
{
    /// <summary>
    /// Keeps tasks in SQL Server 2019 or later, Azure SQL Database or Azure SQL Managed Instance.
    /// Does not connect. The last provider selected wins.
    /// </summary>
    /// <param name="options">The options of <c>WithDurableTasks</c>.</param>
    /// <param name="connectionString">
    /// The SqlClient connection string. The library derives each of its connections from it: it
    /// sets the pool size of the main pool to <see cref="DurableTasksOptions.MainPoolMax"/> and the
    /// command timeouts from the statement timeout options, and gives the control connections their
    /// own application names. The login of the <c>migrate</c> command must be allowed to create the
    /// schema and to change the database options; the application's user needs the database role
    /// <c>mcptasks_app</c> that the schema creates.
    /// </param>
    /// <returns>The same options.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The connection string is empty.</exception>
    /// <remarks>HST-004, SQL-012</remarks>
    public static DurableTasksOptions UseSqlServer(this DurableTasksOptions options, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        options.StorageProviderFactory = services => new SqlServerStorageProvider(
            connectionString,
            services.GetRequiredService<IOptions<DurableTasksOptions>>().Value);
        return options;
    }
}
