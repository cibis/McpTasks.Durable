using McpTasks.Durable.Hosting.Registration;
using Microsoft.Extensions.DependencyInjection;

namespace McpTasks.Durable.Hosting.Contracts;

/// <summary>Adds durable tasks to an MCP server.</summary>
/// <remarks>HST-001</remarks>
public static class DurableTasksMcpServerBuilderExtensions
{
    /// <summary>
    /// Registers durable tasks: every tool call of the server becomes a task that is stored in the
    /// database and run by any instance. This is the only registration the host needs; do not call
    /// <c>WithTasks</c> as well. Options bind from the configuration section <c>Tasks</c>, then
    /// <paramref name="configure"/> runs; it must select a database provider
    /// (<c>UsePostgreSql</c> or <c>UseSqlServer</c>). Calling again only adds
    /// <paramref name="configure"/>, which runs after the earlier delegates.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host still has to: configure a Data Protection key ring and application name shared by all
    /// instances (required outside Development); map the health checks, tagged <c>live</c>,
    /// <c>ready</c> and <c>startup</c>; run
    /// <see cref="DurableTasksHostExtensions.RunDurableTasksCommandAsync"/> before it runs; and
    /// authenticate callers or register an <see cref="IMcpTaskOwnerResolver"/>. Invalid options, a
    /// missing or older database schema, or a failed provider check stop the host at startup.
    /// </para>
    /// <para>HST-001, HST-002, HST-004, HST-005, HST-010…016, HST-022…024, HST-030, HST-037</para>
    /// </remarks>
    /// <param name="builder">The MCP server builder.</param>
    /// <param name="configure">Sets options in code.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static IMcpServerBuilder WithDurableTasks(
        this IMcpServerBuilder builder,
        Action<DurableTasksOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        DurableTasksRegistration.Add(builder, configure);
        return builder;
    }
}
