using McpTasks.Durable.ControlPlane.Contracts;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>The tools the test says this instance has.</summary>
internal sealed class FakeTaskToolCatalog : ITaskToolCatalog
{
    private volatile IReadOnlyCollection<string> _toolNames = ["echo", "report"];

    public IReadOnlyCollection<string> ToolNames
    {
        get => _toolNames;
        set => _toolNames = value;
    }
}
