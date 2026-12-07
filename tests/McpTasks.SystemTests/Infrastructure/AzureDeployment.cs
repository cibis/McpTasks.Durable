using System.Globalization;
using Microsoft.Data.SqlClient;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// The sample server on Azure Container Apps, one app with several replicas behind one ingress URL, and the
/// run's Azure SQL Database (docs/specs/cloud.md CLD-025). What the scenarios do to Compose services is done
/// through <see cref="AzureCli"/>; the database state is read with the administrator connection string, which
/// is used by <see cref="SqlClient"/> only and never shown. The task database is the only evidence: no server
/// log is read (<see cref="Capability.ServerLogs"/>).
/// </summary>
/// <remarks>
/// Logical services map to replicas in the order the replicas appear (<see cref="ReplicaMap"/>): the first is
/// <c>app1</c>, the second <c>app2</c>. The instance row of a replica is found by the instance name label
/// being the replica name (REF-002). Both <see cref="App1"/> and
/// <see cref="App2"/> are the ingress URL: a call lands on any replica.
/// </remarks>
public sealed class AzureDeployment : Deployment
{
    private readonly AzureSettings _settings;
    private readonly AzureTarget _target;
    private readonly AzureCli _cli;
    private readonly ReplicaMap _map = new();
    private IReadOnlyCollection<string> _setKeys = [];
    private int _wanted = 1;
    private IDisposable? _gate;

    private AzureDeployment(AzureSettings settings, ScenarioReport report, IProcessRunner runner)
        : base(report)
    {
        _settings = settings;
        _target = new AzureTarget(settings);
        _cli = new AzureCli(settings, runner, report.Line);
    }

    public override DatabaseProfile Database => DatabaseProfile.SqlServer;

    public override Uri App1 => _settings.BaseUrl;

    public override Uri App2 => _settings.BaseUrl;

    /// <summary>
    /// Sets the server settings of the scenario, leaves one fresh replica running and empties the task tables:
    /// the Azure counterpart of <c>docker compose down</c> and a new project.
    /// </summary>
    public static async Task<AzureDeployment> CreateAsync(
        AzureSettings settings,
        ScenarioReport report,
        string provider,
        IReadOnlyDictionary<string, string> serverSettings,
        CancellationToken cancellationToken)
    {
        if (provider != "sqlserver")
        {
            throw new ArgumentException($"The azure target runs the sqlserver variants only, not {provider}.", nameof(provider));
        }

        var gate = await AzureScenarioGate.EnterAsync(cancellationToken);
        try
        {
            var deployment = new AzureDeployment(settings, report, new SystemProcessRunner()) { _gate = gate };
            report.Line($"Azure target {settings}; server settings: " +
                (serverSettings.Count == 0 ? "library defaults" : string.Join(", ", serverSettings.Select(s => $"{s.Key}={s.Value}"))));
            await deployment.PrepareAsync(serverSettings, cancellationToken);
            return deployment;
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    public override async Task UpAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        _wanted = Math.Max(_wanted, ReplicasFor(arguments));
        await ScaleToWantedAsync(cancellationToken);
    }

    /// <summary>
    /// The replicas the services of a Compose <c>up</c> stand for: <c>app1</c> is one, <c>app2</c> two, and
    /// <c>--scale app-extra=n</c> with <c>app-extra</c> adds n to those two. The other services (database,
    /// migrate, proxy) exist already or have no Azure counterpart.
    /// </summary>
    public static int ReplicasFor(IReadOnlyList<string> arguments)
    {
        var extra = 0;
        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (arguments[i] == "--scale" && arguments[i + 1].StartsWith("app-extra=", StringComparison.Ordinal))
            {
                extra = int.Parse(arguments[i + 1]["app-extra=".Length..], CultureInfo.InvariantCulture);
            }
        }

        if (arguments.Contains("app-extra"))
        {
            return 2 + extra;
        }

        return arguments.Contains("app2") ? 2 : arguments.Contains("app1") ? 1 : 0;
    }

    public override Task KillAsync(string service, CancellationToken cancellationToken) =>
        throw Unsupported(Capability.ReplicaKill);

    public override Task PauseAsync(string service, CancellationToken cancellationToken) =>
        throw Unsupported(Capability.ReplicaPause);

    public override Task UnpauseAsync(string service, CancellationToken cancellationToken) =>
        throw Unsupported(Capability.ReplicaPause);

    /// <summary>
    /// Stops ONE replica of the app by scaling in by one: the CLI has no command to stop a chosen replica
    /// (<see cref="AzureCli"/>), and the platform picks which one ends, gracefully. The database cannot be stopped.
    /// </summary>
    public override async Task StopAsync(string service, CancellationToken cancellationToken)
    {
        if (service == "db")
        {
            throw Unsupported(Capability.DatabaseOutage);
        }

        _wanted = await _cli.StopOneReplicaAsync(cancellationToken);
        await WaitForInstancesAsync(_wanted, cancellationToken);
    }

    /// <summary>Brings the app back to the number of replicas it had before a stop.</summary>
    public override async Task StartAsync(string service, CancellationToken cancellationToken)
    {
        if (service == "db")
        {
            throw Unsupported(Capability.DatabaseOutage);
        }

        await ScaleToWantedAsync(cancellationToken);
    }

    public override Task<Uri> ExtraAppAsync(int index, CancellationToken cancellationToken) =>
        Task.FromResult(_settings.BaseUrl);

    public override Task<string[]> LogsAsync(string service, CancellationToken cancellationToken) =>
        throw Unsupported(Capability.ServerLogs);

    public override Task<string> ContainerAddressAsync(string service, CancellationToken cancellationToken) =>
        throw Unsupported(Capability.StatementLog);

    public override Task<CommandResult> ExecAsync(
        string service,
        IEnumerable<string> command,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? input = null) =>
        throw new NotSupportedException(
            "A command inside a service has no Azure driver: the database is Azure SQL and the app's exec is interactive.");

    public override async Task<IReadOnlyList<string[]>> QueryAsync(
        string sql, CancellationToken cancellationToken, int connectSeconds = 30) =>
        await SqlRows.QueryAsync(_settings.Connection, sql, cancellationToken);

    public override async Task<IReadOnlyDictionary<string, string>> ActiveInstancesAsync(CancellationToken cancellationToken)
    {
        var replicas = await _cli.ReplicasAsync(cancellationToken);
        var logical = _map.Update(replicas);
        var live = await LiveInstancesAsync(replicas, cancellationToken);
        return live.Where(i => logical.ContainsKey(i.Key)).ToDictionary(i => logical[i.Key], i => i.Value);
    }

    public override string InstanceLabel(string logicalName) => _map.ReplicaOf(logicalName) ?? logicalName;

    public override async ValueTask DisposeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            await ReportUnsuccessfulTasksAsync(limit.Token);
            try
            {
                // Leaves the app as the workflow made it, without this scenario's settings.
                await _cli.UpdateAsync(1, new Dictionary<string, string>(), [.. _setKeys], limit.Token);
                Report.Line("Server settings of the scenario removed; one replica left.");
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
            {
                Report.Line($"Could not restore the app: {exception.Message}");
            }
        }
        finally
        {
            _gate?.Dispose();
        }
    }

    private async Task PrepareAsync(IReadOnlyDictionary<string, string> serverSettings, CancellationToken cancellationToken)
    {
        var before = (await QueryAsync("select instance_id from mcptasks.instances where state = 'active'", cancellationToken))
            .Select(r => r[0].ToLowerInvariant())
            .ToHashSet();

        // Settings and one replica; then a restart, so that no replica of an earlier scenario keeps running its tasks.
        _setKeys = [.. serverSettings.Keys];
        await _cli.UpdateAsync(1, serverSettings, [], cancellationToken);
        await _cli.RestartRevisionAsync(cancellationToken);

        // The replicas of the previous run drain for up to the termination grace period (330 s): wait until only
        // the one of the current revision is left, so that no old replica serves calls (per-instance rate limits).
        await _cli.WaitForReplicasAsync(1, TimeSpan.FromMinutes(8), TimeSpan.FromSeconds(5), cancellationToken);
        await WaitForInstancesAsync(1, cancellationToken, before);

        foreach (var table in new[] { "input_requests", "active_tasks", "finished_tasks" })
        {
            await QueryAsync($"delete from mcptasks.{table}", cancellationToken);
        }

        Report.Line("The task tables were emptied; one fresh replica runs.");
    }

    private async Task ScaleToWantedAsync(CancellationToken cancellationToken)
    {
        await _cli.ScaleAsync(_wanted, cancellationToken);
        await WaitForInstancesAsync(_wanted, cancellationToken);
    }

    /// <summary>Waits for exactly <paramref name="count"/> replicas, each with an instance row that is not in <paramref name="known"/>, and a ready app.</summary>
    private async Task WaitForInstancesAsync(
        int count, CancellationToken cancellationToken, IReadOnlySet<string>? known = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        await Wait.UntilAsync(
            async () =>
            {
                var replicas = await _cli.ReplicasAsync(cancellationToken);
                if (replicas.Count != count)
                {
                    return false;
                }

                var live = await LiveInstancesAsync(replicas, cancellationToken);
                if (live.Count != count || (known is not null && live.Values.Any(known.Contains)))
                {
                    return false;
                }

                try
                {
                    using var response = await http.GetAsync(new Uri(_settings.BaseUrl, "/health/ready"), cancellationToken);
                    return response.IsSuccessStatusCode;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            },
            TimeSpan.FromMinutes(10),
            $"{count} replica(s) running, registered and ready",
            cancellationToken,
            TimeSpan.FromSeconds(5));
        _map.Update(await _cli.ReplicasAsync(cancellationToken));
    }

    /// <summary>Replica name to the instance ID of its newest active row.</summary>
    private async Task<IReadOnlyDictionary<string, string>> LiveInstancesAsync(
        IReadOnlyCollection<string> replicas, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(
            $"select {Database.InstanceName}, {Database.InstanceId("instance_id")} from mcptasks.instances " +
            "where state = 'active' order by lease_expires_at",
            cancellationToken);
        var live = new Dictionary<string, string>();
        foreach (var row in rows.Where(r => replicas.Contains(r[0])))
        {
            live[row[0]] = row[1];
        }

        return live;
    }

    private NotSupportedException Unsupported(Capability capability) =>
        new($"{capability} is not available on the azure target: {_target.Why(capability)}");
}

/// <summary>Reads rows with the administrator connection string. The string never leaves this class.</summary>
public static class SqlRows
{
    public static async Task<IReadOnlyList<string[]>> QueryAsync(
        string connection, string sql, CancellationToken cancellationToken)
    {
        try
        {
            await using var sqlConnection = new SqlConnection(connection);
            await sqlConnection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(sql, sqlConnection) { CommandTimeout = 90 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<string[]>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new string[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = reader.IsDBNull(i) ? string.Empty : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)!;
                }

                rows.Add(row);
            }

            return rows;
        }
        catch (SqlException exception)
        {
            // The message of a SqlException does not hold the password; the connection string is removed anyway.
            var message = Secrets.Of(connection).Aggregate(
                exception.Message, (text, secret) => text.Replace(secret, "***", StringComparison.Ordinal));
            throw new InvalidOperationException($"The query failed: {message}");
        }
    }
}
