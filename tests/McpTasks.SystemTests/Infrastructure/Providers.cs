using Xunit;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>The Compose profiles a scenario runs against.</summary>
public static class Providers
{
    public static TheoryData<string> All()
    {
        var data = new TheoryData<string>();
        data.Add("postgres");
        data.Add("sqlserver");
        return data;
    }
}
