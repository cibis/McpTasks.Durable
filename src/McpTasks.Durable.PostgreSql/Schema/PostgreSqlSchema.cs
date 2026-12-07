using System.Globalization;
using System.Reflection;

namespace McpTasks.Durable.PostgreSql.Schema;

/// <summary>The versioned schema scripts embedded in this assembly.</summary>
/// <remarks>PG-009</remarks>
internal static class PostgreSqlSchema
{
    private const string ResourcePrefix = "McpTasks.Durable.PostgreSql.Schema.V";

    /// <summary>The query for the schema version of a database.</summary>
    /// <remarks>PG-009, STO-006</remarks>
    public const string VersionSql = "SELECT mcptasks.schema_version()";

    /// <summary>Reads the scripts in the order they must run.</summary>
    /// <remarks>PG-009</remarks>
    public static IReadOnlyList<PostgreSqlSchemaScript> ReadScripts()
    {
        var assembly = typeof(PostgreSqlSchema).Assembly;

        return
        [
            .. assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                .Select(name => Read(assembly, name))
                .OrderBy(script => script.Version),
        ];
    }

    private static PostgreSqlSchemaScript Read(Assembly assembly, string resourceName)
    {
        // <prefix>0001__initial.sql
        var fileName = resourceName[ResourcePrefix.Length..];
        var version = int.Parse(
            fileName.AsSpan(0, fileName.IndexOf("__", StringComparison.Ordinal)),
            NumberStyles.None,
            CultureInfo.InvariantCulture);

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);

        return new PostgreSqlSchemaScript(version, "V" + fileName, reader.ReadToEnd());
    }
}
