// Compiled into both provider test projects.
using System.Globalization;

#if SQLSERVER_TESTS
namespace McpTasks.Durable.SqlServer.Tests.ControlPlane;
#else
namespace McpTasks.Durable.PostgreSql.Tests.ControlPlane;
#endif

/// <summary>Writes the measured values of a timing test to the test output, passing or failing.</summary>
internal static class TimingReport
{
    /// <summary>One line, <c>TIMING name key=value ...</c>; returns it for use in assertion messages.</summary>
    public static string Write(string test, params (string Key, string Value)[] values)
    {
        var line = "TIMING " + test + " " + string.Join(" ", values.Select(v => $"{v.Key}={v.Value}"));
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        return line;
    }

    public static string Ms(TimeSpan value) =>
        ((long)Math.Round(value.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);

    public static string Ms(double seconds) => Ms(TimeSpan.FromSeconds(seconds));

    public static string List(IEnumerable<TimeSpan> values) => "[" + string.Join(",", values.Select(Ms)) + "]";

    public static string Bounds(double minSeconds, double maxSeconds) =>
        $"{Ms(minSeconds)}..{Ms(maxSeconds)}";
}
