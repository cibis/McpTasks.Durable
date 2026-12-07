using System.Text;
using System.Text.RegularExpressions;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>One statement the database logged, with its parameters, and the instance's address or application name.</summary>
public sealed record LoggedStatement(DateTime At, string Client, string Text);

/// <summary>
/// What app1 sent to the database, switched on by a scenario that has to show it, and not only which rows are
/// different afterwards: the statement log of PostgreSQL, or an Extended Events session of SQL Server
/// (deploy/compose/README.md, "The sqlserver profile"). Both record a statement when it starts, with its
/// parameter values.
/// </summary>
public static partial class StatementLog
{
    private const string Session = "mcptasks_app1";

    public static async Task EnableStatementLogAsync(this Deployment deployment, CancellationToken cancellationToken)
    {
        if (deployment.Database == DatabaseProfile.SqlServer)
        {
            // The recipe of the README with the "starting" events in the place of the "completed" ones.
            await deployment.QueryAsync(
                $"""
                 CREATE EVENT SESSION {Session} ON SERVER
                     ADD EVENT sqlserver.rpc_starting (
                         ACTION (sqlserver.client_app_name)
                         WHERE sqlserver.like_i_sql_unicode_string(sqlserver.client_app_name, N'app1%')),
                     ADD EVENT sqlserver.sql_batch_starting (
                         ACTION (sqlserver.client_app_name)
                         WHERE sqlserver.like_i_sql_unicode_string(sqlserver.client_app_name, N'app1%'))
                     ADD TARGET package0.event_file (SET filename = N'{Session}.xel', max_file_size = 100)
                     WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, EVENT_RETENTION_MODE = NO_EVENT_LOSS);
                 ALTER EVENT SESSION {Session} ON SERVER STATE = START;
                 """,
                cancellationToken);
            return;
        }

        await deployment.QueryAsync("alter system set log_statement = 'all'", cancellationToken);
        await deployment.QueryAsync("alter system set log_line_prefix = '%m [%p] %h '", cancellationToken);
        await deployment.QueryAsync("select pg_reload_conf()", cancellationToken);
    }

    /// <summary>The logged statements of app1, which alone reaches the database through Toxiproxy.</summary>
    public static async Task<IReadOnlyList<LoggedStatement>> StatementsOfApp1Async(
        this Deployment deployment, CancellationToken cancellationToken)
    {
        if (deployment.Database == DatabaseProfile.SqlServer)
        {
            return await ExtendedEventsAsync(deployment, cancellationToken);
        }

        // PostgreSQL sees app1's connections as coming from Toxiproxy.
        var address = await deployment.ContainerAddressAsync("toxiproxy", cancellationToken);
        var statements = await PostgresLogAsync(deployment, cancellationToken);
        return [.. statements.Where(s => s.Client == address)];
    }

    /// <summary>Whether a logged statement writes rows.</summary>
    public static bool IsWrite(this Deployment deployment, LoggedStatement statement) =>
        deployment.Database == DatabaseProfile.SqlServer
            ? SqlServerWrites().IsMatch(statement.Text)
            : PostgresWrites().IsMatch(statement.Text);

    private static async Task<IReadOnlyList<LoggedStatement>> ExtendedEventsAsync(
        Deployment deployment, CancellationToken cancellationToken)
    {
        // One line per event: time, application name and text, separated by tabs. -y 0 keeps long texts whole.
        const string Query =
            $"""
             SET NOCOUNT ON;
             SELECT CONCAT(x.value('(event/@timestamp)[1]', 'varchar(40)'), CHAR(9),
                 x.value('(event/action[@name="client_app_name"]/value)[1]', 'nvarchar(128)'), CHAR(9),
                 REPLACE(REPLACE(REPLACE(
                     x.value('(event/data[@name="statement" or @name="batch_text"]/value)[1]', 'nvarchar(max)'),
                     CHAR(13), N' '), CHAR(10), N' '), CHAR(9), N' '))
             FROM sys.fn_xe_file_target_read_file(N'{Session}*.xel', NULL, NULL, NULL)
             CROSS APPLY (SELECT CAST(event_data AS xml) AS x) AS e;
             """;
        var result = await deployment.ExecAsync(
            "db",
            ["/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa", "-I", "-b", "-y", "0", "-Q", Query],
            TimeSpan.FromMinutes(3),
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Reading the event file failed: {result.Error} {result.Output}");
        }

        return
        [
            .. result.Output.Split('\n')
                .Select(line => Event().Match(line.TrimEnd('\r', ' ')))
                .Where(match => match.Success)
                .Select(match => new LoggedStatement(
                    Deployment.ParseUtc(match.Groups["at"].Value),
                    match.Groups["client"].Value,
                    match.Groups["text"].Value))
                .OrderBy(statement => statement.At),
        ];
    }

    private static async Task<IReadOnlyList<LoggedStatement>> PostgresLogAsync(
        Deployment deployment, CancellationToken cancellationToken)
    {
        var lines = await deployment.LogsAsync("db", cancellationToken);
        var entries = new List<(DateTime At, string Client, StringBuilder Text)>();
        var latestOfProcess = new Dictionary<string, int>();
        string? process = null;
        foreach (var line in lines)
        {
            var match = Entry().Match(line.TrimEnd('\r'));
            if (!match.Success)
            {
                // A continuation line of a statement.
                if (process is not null && line.StartsWith('\t') && latestOfProcess.TryGetValue(process, out var open))
                {
                    entries[open].Text.Append(' ').Append(line.Trim());
                }

                continue;
            }

            process = match.Groups["pid"].Value;
            var message = match.Groups["message"].Value;
            if (match.Groups["level"].Value == "LOG"
                && (message.StartsWith("statement:", StringComparison.Ordinal) || message.StartsWith("execute ", StringComparison.Ordinal)))
            {
                latestOfProcess[process] = entries.Count;
                entries.Add((
                    Deployment.ParseUtc(match.Groups["at"].Value),
                    match.Groups["client"].Value,
                    new StringBuilder(message)));
            }
            else if (match.Groups["level"].Value == "DETAIL" && latestOfProcess.TryGetValue(process, out var index))
            {
                entries[index].Text.Append(" | ").Append(message);
            }
        }

        return [.. entries.Select(e => new LoggedStatement(e.At, e.Client, e.Text.ToString()))];
    }

    [GeneratedRegex(@"^(?<at>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+) UTC \[(?<pid>\d+)\] (?<client>\S*) (?<level>[A-Z]+):\s+(?<message>.*)$")]
    private static partial Regex Entry();

    [GeneratedRegex(@"^(?<at>\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z)\t(?<client>[^\t]*)\t(?<text>.*)$")]
    private static partial Regex Event();

    [GeneratedRegex(@"\b(insert\s+into|update\s+\S+|delete\s+from)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PostgresWrites();

    // T-SQL allows "DELETE TOP (n) FROM t", "INSERT t" and "UPDATE TOP (n) t", so the verb alone counts.
    [GeneratedRegex(@"\b(insert|update|delete|merge)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlServerWrites();
}
