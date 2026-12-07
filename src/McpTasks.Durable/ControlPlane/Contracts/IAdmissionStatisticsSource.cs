using System.Diagnostics.CodeAnalysis;
using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.ControlPlane.Contracts;

/// <summary>
/// The latest admission statistics the instance loop has read. Held in memory: reading never blocks
/// or does I/O. Safe to call from any thread.
/// </summary>
/// <remarks>CTL-028</remarks>
internal interface IAdmissionStatisticsSource
{
    /// <summary>Gets the latest statistics together with their age.</summary>
    /// <param name="statistics">The numbers of the latest successful refresh.</param>
    /// <param name="age">
    /// Monotonic time since that refresh started. It keeps growing while no newer refresh succeeds;
    /// the caller decides how old is too old.
    /// </param>
    /// <returns>
    /// <see langword="false"/> if no refresh has succeeded yet; the out values are then
    /// <see langword="null"/> and <see cref="TimeSpan.Zero"/>.
    /// </returns>
    /// <remarks>CTL-028</remarks>
    public bool TryGetLatest([NotNullWhen(true)] out QueueStatistics? statistics, out TimeSpan age);
}
