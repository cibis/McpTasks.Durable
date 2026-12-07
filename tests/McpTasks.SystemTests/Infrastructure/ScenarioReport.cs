using System.Globalization;
using Xunit;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// Measured values and pass criteria of one scenario, written to the test output and to
/// <c>artifacts/system-tests/&lt;scenario&gt;-&lt;provider&gt;/report.txt</c> by default. All criteria are evaluated before
/// the test fails, so that one failure does not hide the other measurements.
/// </summary>
public sealed class ScenarioReport
{
    private readonly ITestOutputHelper? _output;
    private readonly List<string> _failures = [];
    private readonly Lock _gate = new();

    public ScenarioReport(string scenario, string provider)
    {
        _output = TestContext.Current.TestOutputHelper;
        // MCPTASKS_SYSTEMTESTS_ARTIFACTS (relative to the repository root) keeps the results of an earlier run.
        var root = Environment.GetEnvironmentVariable("MCPTASKS_SYSTEMTESTS_ARTIFACTS") is { Length: > 0 } set
            ? set
            : Path.Combine("artifacts", "system-tests");
        Directory = Path.Combine(RepositoryRoot(), root, $"{scenario}-{provider}");
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(ReportPath, string.Empty);
        Line($"{scenario} on {provider}, started {DateTimeOffset.UtcNow:u}");
    }

    public string Directory { get; }

    private string ReportPath => Path.Combine(Directory, "report.txt");

    public static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "McpTasks.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("McpTasks.slnx was not found above the test binaries.");
    }

    public void Line(string text)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:HH:mm:ss}] {text}");
        lock (_gate)
        {
            File.AppendAllText(ReportPath, line + Environment.NewLine);
            _output?.WriteLine(line);
        }
    }

    /// <summary>Records one pass criterion, or one precondition of the scenario, with what was measured.</summary>
    public void Check(string criterion, bool passed, string measured)
    {
        Line($"{(passed ? "PASS" : "FAIL")}  {criterion}  --  measured: {measured}");
        if (!passed)
        {
            _failures.Add($"{criterion} -- measured: {measured}");
        }
    }

    public void AssertAllPassed() =>
        Assert.True(_failures.Count == 0, "Failed criteria:\n" + string.Join('\n', _failures));
}
