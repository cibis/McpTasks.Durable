using System.Text.RegularExpressions;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>One tool event of the sample server's log (sample server README, "Logs").</summary>
public sealed partial record ToolEvent(DateTime At, string Name, string Marker, string Instance, string? Outcome)
{
    public const string Started = "tool_started";
    public const string Tick = "tool_tick";
    public const string Ended = "tool_ended";

    public static IReadOnlyList<ToolEvent> Parse(IEnumerable<string> lines)
    {
        var events = new List<ToolEvent>();
        foreach (var line in lines)
        {
            var match = Pattern().Match(line);
            if (match.Success)
            {
                events.Add(new ToolEvent(
                    Deployment.ParseUtc(match.Groups["at"].Value),
                    match.Groups["name"].Value,
                    match.Groups["marker"].Value,
                    match.Groups["instance"].Value,
                    match.Groups["outcome"].Success ? match.Groups["outcome"].Value : null));
            }
        }

        return events;
    }

    [GeneratedRegex(@"(?<at>\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z).*?(?<name>tool_started|tool_tick|tool_ended) tool=\S+ marker=(?<marker>\S*) instance=(?<instance>\S+)(?: second=\d+)?(?: outcome=(?<outcome>\S+))?")]
    private static partial Regex Pattern();
}
