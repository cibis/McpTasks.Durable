using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasks.Sample.Authenticated;

/// <summary>The two tools of the authenticated sample.</summary>
/// <remarks>REF-023</remarks>
[McpServerToolType]
internal sealed class AuthenticatedTools
{
    private const int MaxSeconds = 600;

    [McpServerTool(Name = "sleep")]
    [Description("Waits for the given number of seconds (1 to 600).")]
    public static async Task<string> SleepAsync(
        [Description("How long to wait, in seconds.")] int seconds,
        CancellationToken cancellationToken)
    {
        if (seconds < 1 || seconds > MaxSeconds)
        {
            throw new McpException($"sleep needs 1 <= seconds <= {MaxSeconds}; got {seconds}.");
        }

        await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        return $"slept {seconds} s";
    }

    [McpServerTool(Name = "whoami")]
    [Description("Returns the issuer, the subject and the claim types of the user this tool runs as.")]
    public static string WhoAmI(RequestContext<CallToolRequestParams> context)
    {
        var user = context.User;
        var claims = user?.Claims.ToList() ?? [];
        return JsonSerializer.Serialize(new
        {
            iss = claims.FirstOrDefault(c => c.Type == "iss")?.Value,
            sub = claims.FirstOrDefault(c => c.Type == "sub")?.Value,
            claimTypes = claims.Select(c => c.Type).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
        });
    }
}
