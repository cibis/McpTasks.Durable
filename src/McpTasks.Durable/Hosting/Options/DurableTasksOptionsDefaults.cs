using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.Options;

namespace McpTasks.Durable.Hosting.Options;

/// <summary>Fills the defaults that depend on other options, after all configuration has run.</summary>
/// <remarks>HST-012, HST-013</remarks>
internal sealed class DurableTasksOptionsDefaults : IPostConfigureOptions<DurableTasksOptions>
{
    private static readonly TimeSpan AdmissionMaxWaitCeiling = TimeSpan.FromMinutes(30);

    public void PostConfigure(string? name, DurableTasksOptions options)
    {
        var halfTtl = options.TaskTtl / 2;
        options.AdmissionMaxWait ??= halfTtl < AdmissionMaxWaitCeiling ? halfTtl : AdmissionMaxWaitCeiling;
        options.FinishedRetention ??= options.TaskTtl;
    }
}
