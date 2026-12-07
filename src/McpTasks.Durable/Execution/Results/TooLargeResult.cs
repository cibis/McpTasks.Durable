using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace McpTasks.Durable.Execution.Results;

/// <summary>The tool result that is stored in place of one over the result limit.</summary>
/// <remarks>EXE-032</remarks>
internal static class TooLargeResult
{
    /// <summary>A tool error result that names the limit, as the bytes to store.</summary>
    /// <param name="limit">The limit in force, in bytes.</param>
    /// <remarks>EXE-032</remarks>
    public static ReadOnlyMemory<byte> Create(int limit)
    {
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"The tool result was too large: the limit is {limit} bytes. The tool author should return a link to the result instead.");
        var result = new CallToolResult
        {
            ResultType = "complete",
            IsError = true,
            Content = [new TextContentBlock { Text = text }],
        };

        return JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions);
    }
}
