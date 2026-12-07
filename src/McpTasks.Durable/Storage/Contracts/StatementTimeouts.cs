using McpTasks.Durable.Hosting.Contracts;

namespace McpTasks.Durable.Storage.Contracts;

/// <summary>The statement timeout of each connection plane.</summary>
/// <remarks>STO-032</remarks>
internal static class StatementTimeouts
{
    /// <summary>
    /// The timeout every provider applies on <paramref name="plane"/>:
    /// <c>DataStatementTimeout</c> on the data plane, <c>ControlStatementTimeout</c> on the control
    /// planes.
    /// </summary>
    /// <remarks>STO-032, HST-010</remarks>
    public static TimeSpan For(ConnectionPlane plane, DurableTasksOptions options) => plane switch
    {
        ConnectionPlane.Data => options.DataStatementTimeout,
        ConnectionPlane.Heartbeat or ConnectionPlane.InstanceLoop or ConnectionPlane.Leader =>
            options.ControlStatementTimeout,
        _ => throw new ArgumentOutOfRangeException(nameof(plane), plane, null),
    };
}
