using System.Data.Common;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace McpTasks.RuntimeBoard;

/// <summary>
/// The statements of the board, for PostgreSQL and SQL Server (REF-014, REF-034). Every statement is a SELECT. The database clock gives
/// every age and countdown; <c>request</c> and <c>result</c> are never selected, and status
/// messages are cut to 200 characters.
/// </summary>
internal interface IBoardQueries
{
    public string Provider { get; }

    public DbConnection CreateConnection(string connectionString);

    /// <summary>instance_id, state, dead_reason, lease_in_s, claims_15m, labels, is_leader.</summary>
    public string Instances { get; }

    /// <summary>task_id, owner_issuer, owner_subject, status, instance_id, tool_name, status_message,
    /// queued_age_ms, claimed_age_ms, queue_wait_ms, expires_in_s, open_inputs.</summary>
    public string Tasks { get; }

    /// <summary>depth, oldest_ms.</summary>
    public string Queue { get; }

    /// <summary>The last 50: task_id, owner_issuer, owner_subject, instance_id, tool_name, status,
    /// terminal_reason, status_message, queued_ms, run_ms, ended_ago_ms.</summary>
    public string Finished { get; }

    /// <summary>Last 30 minutes: minutes_ago, status, terminal_reason, n.</summary>
    public string PerMinute { get; }

    /// <summary>Last 30 minutes: n, avg_queued_ms, max_queued_ms, avg_run_ms, max_run_ms.</summary>
    public string Stats { get; }
}

internal sealed class PostgresQueries : IBoardQueries
{
    public string Provider => "postgresql";

    public DbConnection CreateConnection(string connectionString) => new NpgsqlConnection(connectionString);

    public string Instances => """
        SELECT i.instance_id::text AS instance_id, i.state, i.dead_reason,
               EXTRACT(EPOCH FROM (i.lease_expires_at - now()))::float8 AS lease_in_s,
               i.claims_15m, i.labels,
               (i.state = 'active' AND i.lease_expires_at > now()
                AND i.instance_id = (SELECT l.instance_id FROM mcptasks.instances l
                                     WHERE l.state = 'active' AND l.lease_expires_at > now()
                                     ORDER BY l.instance_id LIMIT 1)) AS is_leader
        FROM mcptasks.instances i
        ORDER BY i.instance_id
        """;

    public string Tasks => """
        SELECT replace(a.task_id::text, '-', '') AS task_id, a.owner_issuer, a.owner_subject, a.status,
               a.instance_id::text AS instance_id, a.tool_name, left(a.status_message, 200) AS status_message,
               (EXTRACT(EPOCH FROM (now() - a.queued_at)) * 1000)::bigint AS queued_age_ms,
               (EXTRACT(EPOCH FROM (now() - a.claimed_at)) * 1000)::bigint AS claimed_age_ms,
               (EXTRACT(EPOCH FROM (coalesce(a.claimed_at, now()) - a.queued_at)) * 1000)::bigint AS queue_wait_ms,
               EXTRACT(EPOCH FROM (a.expires_at - now()))::float8 AS expires_in_s,
               (SELECT count(*) FROM mcptasks.input_requests r
                WHERE r.task_id = a.task_id AND r.answered_at IS NULL)::int AS open_inputs
        FROM mcptasks.active_tasks a
        ORDER BY a.queued_at, a.task_id
        LIMIT 1000
        """;

    public string Queue => """
        SELECT count(*)::int AS depth,
               (EXTRACT(EPOCH FROM (now() - min(queued_at))) * 1000)::bigint AS oldest_ms
        FROM mcptasks.active_tasks WHERE status = 'queued'
        """;

    public string Finished => """
        SELECT replace(task_id::text, '-', '') AS task_id, owner_issuer, owner_subject,
               instance_id::text AS instance_id, tool_name, status, terminal_reason,
               left(status_message, 200) AS status_message, queued_ms, run_ms,
               (EXTRACT(EPOCH FROM (now() - ended_at)) * 1000)::bigint AS ended_ago_ms
        FROM mcptasks.finished_tasks
        ORDER BY ended_at DESC
        LIMIT 50
        """;

    public string PerMinute => """
        SELECT minutes_ago, status, terminal_reason, count(*)::int AS n
        FROM (SELECT floor(EXTRACT(EPOCH FROM (now() - ended_at)) / 60)::int AS minutes_ago, status, terminal_reason
              FROM mcptasks.finished_tasks
              WHERE ended_at > now() - interval '30 minutes') x
        GROUP BY minutes_ago, status, terminal_reason
        """;

    public string Stats => """
        SELECT count(*)::int AS n, avg(queued_ms)::float8 AS avg_queued_ms, max(queued_ms) AS max_queued_ms,
               avg(run_ms)::float8 AS avg_run_ms, max(run_ms) AS max_run_ms
        FROM mcptasks.finished_tasks
        WHERE ended_at > now() - interval '30 minutes'
        """;
}

/// <summary>
/// The same statements for SQL Server and Azure SQL Database (REF-034, REF-035). Ids are lower-cased
/// as PostgreSQL prints them; the leader is the first live instance in the database's own ordering
/// of <c>instance_id</c>; times come from <c>SYSUTCDATETIME()</c>. Only the columns the read-only
/// login may select appear.
/// </summary>
internal sealed class SqlServerQueries : IBoardQueries
{
    public string Provider => "sqlserver";

    /// <summary>Always encrypted: Encrypt=False is raised to True. The server certificate is validated unless the string says TrustServerCertificate=True.</summary>
    public DbConnection CreateConnection(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (builder.Encrypt == SqlConnectionEncryptOption.Optional)
        {
            builder.Encrypt = SqlConnectionEncryptOption.Mandatory;
        }

        return new SqlConnection(builder.ConnectionString);
    }

    public string Instances => """
        SELECT LOWER(CONVERT(varchar(36), i.instance_id)) AS instance_id, i.state, i.dead_reason,
               CAST(DATEDIFF_BIG(millisecond, SYSUTCDATETIME(), i.lease_expires_at) AS float) / 1000.0 AS lease_in_s,
               i.claims_15m, i.labels,
               CAST(CASE WHEN i.state = N'active' AND i.lease_expires_at > SYSUTCDATETIME()
                          AND i.instance_id = (SELECT TOP (1) l.instance_id FROM mcptasks.instances l
                                               WHERE l.state = N'active' AND l.lease_expires_at > SYSUTCDATETIME()
                                               ORDER BY l.instance_id)
                         THEN 1 ELSE 0 END AS bit) AS is_leader
        FROM mcptasks.instances i
        ORDER BY i.instance_id
        """;

    public string Tasks => """
        SELECT TOP (1000) LOWER(REPLACE(CONVERT(varchar(36), a.task_id), '-', '')) AS task_id,
               a.owner_issuer, a.owner_subject, a.status,
               LOWER(CONVERT(varchar(36), a.instance_id)) AS instance_id, a.tool_name,
               LEFT(a.status_message, 200) AS status_message,
               DATEDIFF_BIG(millisecond, a.queued_at, SYSUTCDATETIME()) AS queued_age_ms,
               DATEDIFF_BIG(millisecond, a.claimed_at, SYSUTCDATETIME()) AS claimed_age_ms,
               DATEDIFF_BIG(millisecond, a.queued_at, COALESCE(a.claimed_at, SYSUTCDATETIME())) AS queue_wait_ms,
               CAST(DATEDIFF_BIG(millisecond, SYSUTCDATETIME(), a.expires_at) AS float) / 1000.0 AS expires_in_s,
               (SELECT COUNT(*) FROM mcptasks.input_requests r
                WHERE r.task_id = a.task_id AND r.answered_at IS NULL) AS open_inputs
        FROM mcptasks.active_tasks a
        ORDER BY a.queued_at, a.task_id
        """;

    public string Queue => """
        SELECT COUNT(*) AS depth,
               DATEDIFF_BIG(millisecond, MIN(queued_at), SYSUTCDATETIME()) AS oldest_ms
        FROM mcptasks.active_tasks WHERE status = N'queued'
        """;

    public string Finished => """
        SELECT TOP (50) LOWER(REPLACE(CONVERT(varchar(36), task_id), '-', '')) AS task_id, owner_issuer, owner_subject,
               LOWER(CONVERT(varchar(36), instance_id)) AS instance_id, tool_name, status, terminal_reason,
               LEFT(status_message, 200) AS status_message, queued_ms, run_ms,
               DATEDIFF_BIG(millisecond, ended_at, SYSUTCDATETIME()) AS ended_ago_ms
        FROM mcptasks.finished_tasks
        ORDER BY ended_at DESC
        """;

    public string PerMinute => """
        SELECT minutes_ago, status, terminal_reason, COUNT(*) AS n
        FROM (SELECT DATEDIFF_BIG(millisecond, ended_at, SYSUTCDATETIME()) / 60000 AS minutes_ago, status, terminal_reason
              FROM mcptasks.finished_tasks
              WHERE ended_at > DATEADD(minute, -30, SYSUTCDATETIME())) x
        GROUP BY minutes_ago, status, terminal_reason
        """;

    public string Stats => """
        SELECT COUNT(*) AS n, AVG(CAST(queued_ms AS float)) AS avg_queued_ms, MAX(queued_ms) AS max_queued_ms,
               AVG(CAST(run_ms AS float)) AS avg_run_ms, MAX(run_ms) AS max_run_ms
        FROM mcptasks.finished_tasks
        WHERE ended_at > DATEADD(minute, -30, SYSUTCDATETIME())
        """;
}
