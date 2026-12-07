using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer.Schema;

/// <summary>The embedded schema scripts and the schema version query.</summary>
/// <remarks>STO-006, STO-007, STO-037, SQL-011</remarks>
internal static partial class SqlServerSchema
{
    // "Cannot find either column or the user-defined function": the version function is not there.
    private const int FunctionNotFound = 4121;

    private const string VersionSql = "SELECT mcptasks.schema_version();";

    /// <summary>All scripts, in version order, numbered from 1 without gaps.</summary>
    /// <remarks>STO-006</remarks>
    public static IReadOnlyList<SqlServerSchemaScript> Scripts { get; } = Load();

    /// <summary>The version of the last script.</summary>
    /// <remarks>STO-006</remarks>
    public static int ExpectedVersion => Scripts[^1].Version;

    /// <summary>
    /// The version in the database of <paramref name="connection"/>; null when it has none. Any
    /// other failure, such as a missing permission, is thrown.
    /// </summary>
    /// <remarks>STO-007, STO-037</remarks>
    public static async Task<int?> ReadVersionAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = VersionSql;
            try
            {
                var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return value is int version ? version : null;
            }
            catch (SqlException exception) when (exception.Number == FunctionNotFound)
            {
                return null;
            }
        }
    }

    private static List<SqlServerSchemaScript> Load()
    {
        var assembly = typeof(SqlServerSchema).Assembly;
        var scripts = new List<SqlServerSchemaScript>();
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var match = ScriptName().Match(resource);
            if (!match.Success)
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            scripts.Add(new SqlServerSchemaScript(
                int.Parse(match.Groups["version"].ValueSpan, CultureInfo.InvariantCulture),
                match.Groups["name"].Value,
                reader.ReadToEnd()));
        }

        scripts.Sort((left, right) => left.Version.CompareTo(right.Version));
        if (scripts.Count == 0 || scripts.Where((script, index) => script.Version != index + 1).Any())
        {
            throw new InvalidOperationException("The schema scripts must be numbered from 1 without gaps.");
        }

        return scripts;
    }

    [GeneratedRegex(@"\.(?<name>V(?<version>\d{4})__\w+\.sql)$", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptName();
}
