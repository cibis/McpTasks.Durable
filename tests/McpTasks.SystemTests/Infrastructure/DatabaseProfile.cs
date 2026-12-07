namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// What differs between the two Compose profiles (deploy/compose/README.md, "The sqlserver profile"):
/// service names, ports, the proxy, the command-line client and the SQL dialect of the reads.
/// </summary>
public abstract class DatabaseProfile
{
    private static readonly string[] SuffixedServices = ["db", "migrate", "app1", "app2", "app-extra"];

    public static DatabaseProfile Postgres { get; } = new PostgresProfile();

    public static DatabaseProfile SqlServer { get; } = new SqlServerProfile();

    /// <summary>The Compose profile.</summary>
    public abstract string Name { get; }

    public abstract string DefaultDatabasePort { get; }

    /// <summary>The database clock in UTC, as text <see cref="Deployment.ParseUtc"/> reads.</summary>
    public string NowSql => $"select {Utc(ClockExpression)}";

    protected abstract string ClockExpression { get; }

    public static DatabaseProfile Of(string name) => name switch
    {
        "postgres" => Postgres,
        "sqlserver" => SqlServer,
        _ => throw new ArgumentException($"Unknown Compose profile {name}.", nameof(name)),
    };

    /// <summary>
    /// The service name in this profile of a logical name (<c>db</c>, <c>migrate</c>, <c>app1</c>, ...), also in
    /// the <c>name=replicas</c> form of <c>--scale</c>. Everything else is returned unchanged.
    /// </summary>
    public string Service(string argument)
    {
        var parts = argument.Split('=', 2);
        return SuffixedServices.Contains(parts[0])
            ? parts[0] + ServiceSuffix + (parts.Length == 2 ? "=" + parts[1] : string.Empty)
            : argument;
    }

    protected virtual string ServiceSuffix => string.Empty;

    /// <summary>
    /// The command that runs SQL in the database container, as the schema owner or an administrator. It prints
    /// one line per row, columns separated by <c>|</c>, and exits non-zero on an error.
    /// </summary>
    public abstract IReadOnlyList<string> QueryCommand(string sql, int connectSeconds);

    /// <summary>A timestamp column or expression as ISO 8601 text in UTC.</summary>
    public abstract string Utc(string expression);

    /// <summary>A task ID column as the 32 hexadecimal digits of the wire.</summary>
    public abstract string TaskId(string column);

    /// <summary>An instance ID column as lower-case text with hyphens.</summary>
    public abstract string InstanceId(string column);

    /// <summary>The instance name in <c>instances.labels</c>.</summary>
    public abstract string InstanceName { get; }

    /// <summary>The lowest instance ID, in the database's order, among the live active rows (STO-045).</summary>
    public abstract string LeaderSql { get; }

    /// <summary>
    /// Every task row naming the instance, with something that changes when the row is written: the writing
    /// transaction on PostgreSQL, a hash of the content on SQL Server.
    /// </summary>
    public abstract string RowsOfInstanceSql(string instanceId);

    private sealed class PostgresProfile : DatabaseProfile
    {
        public override string Name => "postgres";

        public override string DefaultDatabasePort => "25432";

        protected override string ClockExpression => "clock_timestamp()";

        public override string InstanceName => "labels::jsonb->>'name'";

        public override string LeaderSql =>
            "select instance_id::text from mcptasks.instances where state = 'active' and lease_expires_at > now() " +
            "order by instance_id limit 1";

        public override IReadOnlyList<string> QueryCommand(string sql, int connectSeconds) =>
            ["psql", "-U", "mcptasks_owner", "-d", "mcptasks", "-v", "ON_ERROR_STOP=1", "-q", "-At", "-F", "|", "-c", sql];

        public override string Utc(string expression) =>
            $"""to_char(({expression}) at time zone 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US')""";

        public override string TaskId(string column) => $@"replace(replace({column}::text, '-', ''), '\x', '')";

        public override string InstanceId(string column) => $"{column}::text";

        public override string RowsOfInstanceSql(string instanceId) =>
            $"""
             select 'finished', task_id::text, xmin::text, md5(f::text) from mcptasks.finished_tasks f where instance_id = '{instanceId}'
             union all
             select 'active', task_id::text, xmin::text, md5(a::text) from mcptasks.active_tasks a where instance_id = '{instanceId}'
             """;
    }

    private sealed class SqlServerProfile : DatabaseProfile
    {
        public override string Name => "sqlserver";

        public override string DefaultDatabasePort => "21433";

        protected override string ServiceSuffix => "-sqlserver";

        protected override string ClockExpression => "SYSUTCDATETIME()";

        public override string InstanceName => "JSON_VALUE(labels, '$.name')";

        public override string LeaderSql =>
            $"select top (1) {InstanceId("instance_id")} from mcptasks.instances " +
            "where state = 'active' and lease_expires_at > SYSUTCDATETIME() order by instance_id";

        public override IReadOnlyList<string> QueryCommand(string sql, int connectSeconds) =>
        [
            "/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa", "-d", "mcptasks", "-I", "-b",
            "-l", connectSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "-t", "60",
            "-h", "-1", "-W", "-s", "|", "-Q", "SET NOCOUNT ON; " + sql,
        ];

        // The times are datetime2 in UTC already (SQL-005).
        public override string Utc(string expression) => $"convert(varchar(33), {expression}, 126)";

        public override string TaskId(string column) => $"lower(replace(convert(varchar(36), {column}), '-', ''))";

        public override string InstanceId(string column) => $"lower(convert(varchar(36), {column}))";

        public override string RowsOfInstanceSql(string instanceId) =>
            $"""
             select 'finished', convert(varchar(36), f.task_id), convert(varchar(64), hashbytes('SHA2_256',
                 (select f.* for json path, include_null_values, without_array_wrapper)), 2)
             from mcptasks.finished_tasks f where f.instance_id = '{instanceId}'
             union all
             select 'active', convert(varchar(36), a.task_id), convert(varchar(64), hashbytes('SHA2_256',
                 (select a.* for json path, include_null_values, without_array_wrapper)), 2)
             from mcptasks.active_tasks a where a.instance_id = '{instanceId}'
             """;
    }
}
