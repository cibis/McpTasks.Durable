using Xunit;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>All scenarios share the host ports and the machine, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SystemSuite
{
    public const string Name = "system";
}
