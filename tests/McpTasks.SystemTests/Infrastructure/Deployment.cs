using System.Globalization;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// What a scenario does to the deployment under test and reads from it: start, stop, kill and pause
/// instances, read the instance list, read database rows and, on Compose, the logs. <see cref="ComposeDeployment"/> is
/// Docker Compose on this machine; <see cref="AzureDeployment"/> is the sample server on Azure Container Apps.
/// <see cref="CreateAsync"/> picks one by <see cref="SystemTarget.Current"/>. Service names are the logical ones
/// of Compose: <c>db</c>, <c>app1</c>, <c>app2</c>, <c>app-extra</c>.
/// </summary>
public abstract class Deployment : IAsyncDisposable
{
    protected Deployment(ScenarioReport report) => Report = report;

    /// <summary>The Compose profile and what differs with it.</summary>
    public abstract DatabaseProfile Database { get; }

    public abstract Uri App1 { get; }

    public abstract Uri App2 { get; }

    protected ScenarioReport Report { get; }

    /// <summary>Creates an empty deployment on the selected target.</summary>
    /// <param name="report">Where measurements go.</param>
    /// <param name="provider">The Compose profile (<c>sqlserver</c> on Azure).</param>
    /// <param name="settings">Extra server settings (<c>Tasks__*</c>) for the migrate job and every app.</param>
    /// <param name="variables">Compose variables, such as <c>MCPTASKS_DB_CPUS</c> (ignored on Azure).</param>
    /// <param name="cancellationToken">Cancels the preparation.</param>
    public static async Task<Deployment> CreateAsync(
        ScenarioReport report,
        string provider,
        IReadOnlyDictionary<string, string> settings,
        IReadOnlyDictionary<string, string>? variables,
        CancellationToken cancellationToken) =>
        SystemTarget.Current is AzureTarget azure
            ? await AzureDeployment.CreateAsync(azure.Settings, report, provider, settings, cancellationToken)
            : await ComposeDeployment.CreateComposeAsync(report, provider, settings, variables, cancellationToken);

    public static DateTime ParseUtc(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>Starts the named services, or all of them (Compose: <c>up --wait</c>; Azure: scales to the replicas they stand for).</summary>
    public abstract Task UpAsync(CancellationToken cancellationToken, params string[] arguments);

    /// <summary>Ends a service abruptly.</summary>
    public abstract Task KillAsync(string service, CancellationToken cancellationToken);

    public abstract Task PauseAsync(string service, CancellationToken cancellationToken);

    public abstract Task UnpauseAsync(string service, CancellationToken cancellationToken);

    /// <summary>Stops a service.</summary>
    public abstract Task StopAsync(string service, CancellationToken cancellationToken);

    public abstract Task StartAsync(string service, CancellationToken cancellationToken);

    /// <summary>The address of one replica of <c>app-extra</c>.</summary>
    public abstract Task<Uri> ExtraAppAsync(int index, CancellationToken cancellationToken);

    /// <summary>The log of a service, oldest line first. Compose only (<see cref="Capability.ServerLogs"/>).</summary>
    public abstract Task<string[]> LogsAsync(string service, CancellationToken cancellationToken);

    /// <summary>The address of a service's container on the project network.</summary>
    public abstract Task<string> ContainerAddressAsync(string service, CancellationToken cancellationToken);

    /// <summary>A command inside a running service.</summary>
    public abstract Task<CommandResult> ExecAsync(
        string service,
        IEnumerable<string> command,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? input = null);

    /// <summary>
    /// Runs SQL against the scenario's database (administrator) and returns the rows, one array of column texts each.
    /// </summary>
    public abstract Task<IReadOnlyList<string[]>> QueryAsync(
        string sql, CancellationToken cancellationToken, int connectSeconds = 30);

    /// <summary>The active instance row of each instance name: name to instance ID.</summary>
    public abstract Task<IReadOnlyDictionary<string, string>> ActiveInstancesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The name an instance of a logical service gives itself: the service name on Compose (also <c>instance=</c> in
    /// its log lines), the replica name on Azure.
    /// </summary>
    public virtual string InstanceLabel(string logicalName) => logicalName;

    public abstract ValueTask DisposeAsync();

    public async Task<string> ScalarAsync(string sql, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(sql, cancellationToken);
        return rows.Count == 0 ? string.Empty : rows[0][0];
    }

    public async Task<long> CountAsync(string sql, CancellationToken cancellationToken) =>
        long.Parse(await ScalarAsync(sql, cancellationToken), CultureInfo.InvariantCulture);

    /// <summary>The database clock in UTC; the containers' logs run on the same clock.</summary>
    public async Task<DateTime> DatabaseNowAsync(CancellationToken cancellationToken) =>
        ParseUtc(await ScalarAsync(Database.NowSql, cancellationToken));

    /// <summary>When the lease of an instance runs out, on the database clock.</summary>
    public async Task<DateTime> LeaseEndAsync(string instanceId, CancellationToken cancellationToken) =>
        ParseUtc(await ScalarAsync(
            $"select {Database.Utc("lease_expires_at")} from mcptasks.instances where instance_id = '{instanceId}'",
            cancellationToken));

    /// <summary>
    /// How the tasks that did not complete ended, with their status messages: shows tasks ended because no
    /// instance ran them any more or because their outcome could not be stored (EXE-037, EXE-039), which a
    /// scenario's own criteria may not look at. A note for the reader, not a criterion.
    /// </summary>
    protected async Task ReportUnsuccessfulTasksAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = await QueryAsync(
                """
                select status, coalesce(terminal_reason, ''), coalesce(status_message, ''), count(*)
                from mcptasks.finished_tasks
                where status <> 'completed'
                group by status, coalesce(terminal_reason, ''), coalesce(status_message, '')
                """,
                cancellationToken);
            Report.Line("Finished tasks that did not complete, at the end (status/reason \"status message\": count): " +
                (rows.Count == 0 ? "none" : string.Join("; ", rows.Select(r => $"{r[0]}/{r[1]} \"{r[2]}\": {r[3]}"))));
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException)
        {
            Report.Line($"Could not read how the tasks ended: {exception.Message}");
        }
    }
}
