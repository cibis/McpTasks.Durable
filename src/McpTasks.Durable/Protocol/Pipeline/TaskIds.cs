using System.Buffers;

namespace McpTasks.Durable.Protocol.Pipeline;

/// <summary>The wire form of a task ID and an input request key: 32 lowercase hexadecimal characters.</summary>
/// <remarks>PRO-001, PRO-021, PRO-024</remarks>
internal static class TaskIds
{
    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    public static string ToWire(Guid id) => id.ToString("N");

    public static bool TryParse(string? value, out Guid id)
    {
        if (value is { Length: 32 } && !value.AsSpan().ContainsAnyExcept(LowerHex))
        {
            return Guid.TryParseExact(value, "N", out id);
        }

        id = default;
        return false;
    }
}
