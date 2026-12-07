using System.Reflection;
using System.Text.Json;

namespace McpTasks.Durable.SqlServer.Tests.Database;

/// <summary>
/// <c>azure-groups.json</c> (the test classes the Azure SQL Database run splits into jobs) and the
/// test classes of this assembly agree (at most 4 groups). It needs no database. The groups run in a process of their
/// own, never together with the Conformance classes: their fixture has a semaphore apart from ExternalClassGate.
/// </summary>
public sealed class AzureGroupsTests
{
    private const int MaxGroups = 4;

    private static readonly Lazy<Groups> File = new(Load);

    [Fact]
    public void Groups_AreAtMostFourWithNames()
    {
        var groups = File.Value.Grouped;

        Assert.InRange(groups.Count, 1, MaxGroups);
        Assert.All(groups, group => Assert.False(string.IsNullOrWhiteSpace(group.Name)));
        Assert.Equal(groups.Count, groups.Select(group => group.Name).Distinct().Count());
        Assert.All(groups, group => Assert.NotEmpty(group.Classes));
    }

    [Fact]
    public void Groups_ListEveryClassWithATestThatRunsInAzureExactlyOnce()
    {
        var listed = File.Value.Grouped.SelectMany(group => group.Classes).ToList();
        var duplicates = listed.GroupBy(name => name).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var missing = Classes().Where(c => c.HasAzureTest).Select(c => c.Name).Except(listed).ToList();

        Assert.True(duplicates.Count == 0, $"Listed twice: {string.Join(", ", duplicates)}");
        Assert.True(missing.Count == 0, $"In no group: {string.Join(", ", missing)}");
    }

    [Fact]
    public void Groups_ListOnlyTestClassesThatExistAndRunInAzure()
    {
        var classes = Classes().ToDictionary(c => c.Name);
        var unknown = File.Value.Grouped.SelectMany(group => group.Classes)
            .Concat(File.Value.OwnServer)
            .Where(name => !classes.ContainsKey(name))
            .ToList();
        var allOwn = File.Value.Grouped.SelectMany(group => group.Classes)
            .Where(name => classes.TryGetValue(name, out var c) && !c.HasAzureTest)
            .ToList();

        Assert.True(unknown.Count == 0, $"Not a test class of this assembly: {string.Join(", ", unknown)}");
        Assert.True(allOwn.Count == 0, $"Only Server=Own tests, so ownServer: {string.Join(", ", allOwn)}");
    }

    [Fact]
    public void OwnServer_IsExactlyTheClassesWhoseTestsAreAllOwn()
    {
        var expected = Classes().Where(c => !c.HasAzureTest).Select(c => c.Name).Order(StringComparer.Ordinal);

        Assert.Equal(expected, File.Value.OwnServer.Order(StringComparer.Ordinal));
        Assert.Equal(File.Value.OwnServer.Count, File.Value.OwnServer.Distinct().Count());
    }

    [Fact]
    public void Groups_LeaveOutTheConformanceClasses()
    {
        var listed = File.Value.Grouped.SelectMany(group => group.Classes).Concat(File.Value.OwnServer);

        Assert.DoesNotContain(listed, name => name.Contains(".Conformance.", StringComparison.Ordinal));
    }

    private static Groups Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "azure-groups.json");
        using var document = JsonDocument.Parse(System.IO.File.ReadAllText(path));
        var root = document.RootElement;
        var groups = root.GetProperty("groups").EnumerateArray()
            .Select(group => new Group(
                group.GetProperty("name").GetString() ?? string.Empty,
                [.. group.GetProperty("classes").EnumerateArray().Select(c => c.GetString() ?? string.Empty)]))
            .ToList();
        var own = root.GetProperty("ownServer").EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToList();
        return new Groups(groups, own);
    }

    /// <summary>The test classes of this assembly, the conformance suite and this class left out (they run in no Azure group).</summary>
    private static IEnumerable<TestClass> Classes() =>
        typeof(AzureGroupsTests).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type != typeof(AzureGroupsTests) &&
                           type.Namespace?.EndsWith(".Conformance", StringComparison.Ordinal) != true)
            .Select(type => (Type: type, Tests: type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(method => method.GetCustomAttributes<FactAttribute>(inherit: true).Any())
                .ToList()))
            .Where(c => c.Tests.Count > 0)
            .Select(c => new TestClass(
                c.Type.FullName!,
                !IsOwn(c.Type) && c.Tests.Any(method => !IsOwn(method))));

    private static bool IsOwn(MemberInfo member) =>
        member.GetCustomAttributes<TraitAttribute>(inherit: true)
            .Any(trait => trait is { Name: "Server", Value: "Own" });

    private sealed record Group(string Name, IReadOnlyList<string> Classes);

    private sealed record Groups(IReadOnlyList<Group> Grouped, IReadOnlyList<string> OwnServer);

    private sealed record TestClass(string Name, bool HasAzureTest);
}
