using System.Globalization;
using Xunit;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>
/// The reference deployment of <c>deploy/compose</c> under a Compose project and host ports of its own
/// (deploy/compose/README.md, "Variables"). Created empty; removed with its volume on disposal.
/// </summary>
public sealed class ComposeDeployment : Deployment
{
    private static readonly SemaphoreSlim BuildGate = new(1, 1);
    private static bool s_built;

    private readonly Dictionary<string, string> _environment;
    private readonly string _composeFile;

    private ComposeDeployment(ScenarioReport report, string provider, Dictionary<string, string> environment)
        : base(report)
    {
        Database = DatabaseProfile.Of(provider);
        _environment = environment;
        _composeFile = Path.Combine(ScenarioReport.RepositoryRoot(), "deploy", "compose", "compose.yaml");
    }

    /// <summary>The Compose profile and what differs with it. Methods here take logical service names.</summary>
    public override DatabaseProfile Database { get; }

    public override Uri App1 => AppUri("MCPTASKS_APP1_PORT");

    public override Uri App2 => AppUri("MCPTASKS_APP2_PORT");

    public string ProjectName => _environment["MCPTASKS_PROJECT"];

    /// <summary>Removes what an earlier run left in this project and builds the server image once per run.</summary>
    /// <param name="report">Where measurements go.</param>
    /// <param name="provider">The Compose profile.</param>
    /// <param name="settings">Extra server settings (<c>Tasks__*</c>) for the migrate job and every app.</param>
    /// <param name="variables">Compose variables, such as <c>MCPTASKS_DB_CPUS</c>.</param>
    /// <param name="cancellationToken">Cancels the preparation.</param>
    public static async Task<ComposeDeployment> CreateComposeAsync(
        ScenarioReport report,
        string provider,
        IReadOnlyDictionary<string, string> settings,
        IReadOnlyDictionary<string, string>? variables,
        CancellationToken cancellationToken)
    {
        var envFile = Path.Combine(report.Directory, "app.env");
        await File.WriteAllTextAsync(
            envFile,
            string.Concat(settings.Select(s => $"{s.Key}={s.Value}\n")),
            cancellationToken);

        var environment = new Dictionary<string, string>
        {
            ["MCPTASKS_PROJECT"] = Setting("MCPTASKS_SYSTEMTESTS_PROJECT", "mcptasks-systemtests"),
            ["MCPTASKS_SERVER_IMAGE"] = Setting("MCPTASKS_SYSTEMTESTS_IMAGE", "mcptasks-systemtests-server:local"),
            ["MCPTASKS_APP1_PORT"] = Setting("MCPTASKS_SYSTEMTESTS_APP1_PORT", "28081"),
            ["MCPTASKS_APP2_PORT"] = Setting("MCPTASKS_SYSTEMTESTS_APP2_PORT", "28082"),
            ["MCPTASKS_DB_PORT"] = Setting("MCPTASKS_SYSTEMTESTS_DB_PORT", DatabaseProfile.Of(provider).DefaultDatabasePort),
            ["MCPTASKS_TOXIPROXY_PORT"] = Setting("MCPTASKS_SYSTEMTESTS_TOXIPROXY_PORT", "28474"),
            ["MCPTASKS_APP_ENV_FILE"] = envFile,
            ["MCPTASKS_GRACE_SECONDS"] = "45",
            ["MCPTASKS_DB_CPUS"] = "0",
            ["MCPTASKS_DB_MAX_CONNECTIONS"] = "300",
        };
        if (variables is not null)
        {
            foreach (var (name, value) in variables)
            {
                environment[name] = value;
            }
        }

        var deployment = new ComposeDeployment(report, provider, environment);
        report.Line($"Compose project {deployment.ProjectName}; server settings: " +
            (settings.Count == 0 ? "library defaults" : string.Join(", ", settings.Select(s => $"{s.Key}={s.Value}"))));
        if (variables is { Count: > 0 })
        {
            report.Line("Compose variables: " + string.Join(", ", variables.Select(s => $"{s.Key}={s.Value}")));
        }

        await deployment.DownAsync(cancellationToken);
        await deployment.BuildOnceAsync(cancellationToken);
        return deployment;
    }

    /// <summary><c>docker compose up --wait</c> for the named services, or all of them.</summary>
    public override Task UpAsync(CancellationToken cancellationToken, params string[] arguments) =>
        ComposeAsync(["up", "--wait", "--no-recreate", .. arguments.Select(Database.Service)], cancellationToken);

    public override Task KillAsync(string service, CancellationToken cancellationToken) =>
        ComposeAsync(["kill", Database.Service(service)], cancellationToken);

    public override Task PauseAsync(string service, CancellationToken cancellationToken) =>
        ComposeAsync(["pause", Database.Service(service)], cancellationToken);

    public override Task UnpauseAsync(string service, CancellationToken cancellationToken) =>
        ComposeAsync(["unpause", Database.Service(service)], cancellationToken);

    public override Task StopAsync(string service, CancellationToken cancellationToken) =>
        ComposeAsync(["stop", Database.Service(service)], cancellationToken);

    public override Task StartAsync(string service, CancellationToken cancellationToken) =>
        ComposeAsync(["start", Database.Service(service)], cancellationToken);

    /// <summary>The host address of one replica of <c>app-extra</c>.</summary>
    public override async Task<Uri> ExtraAppAsync(int index, CancellationToken cancellationToken)
    {
        var result = await ComposeAsync(
            ["port", "--index", index.ToString(CultureInfo.InvariantCulture), Database.Service("app-extra"), "8080"],
            cancellationToken);
        return new Uri("http://" + result.Output.Trim());
    }

    /// <summary>The log of a service without the Compose prefix, oldest line first per container.</summary>
    public override async Task<string[]> LogsAsync(string service, CancellationToken cancellationToken)
    {
        var result = await ComposeAsync(
            ["logs", "--no-color", "--no-log-prefix", Database.Service(service)], cancellationToken);
        return (result.Output + "\n" + result.Error).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>The address of a service's container on the project network.</summary>
    public override async Task<string> ContainerAddressAsync(string service, CancellationToken cancellationToken)
    {
        var id = (await ComposeAsync(["ps", "-q", Database.Service(service)], cancellationToken)).Output.Trim();
        var result = await CommandLine.RunAsync(
            "docker",
            ["inspect", "-f", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", id],
            null,
            TimeSpan.FromMinutes(1),
            cancellationToken);
        return result.ExitCode == 0
            ? result.Output.Trim()
            : throw new InvalidOperationException($"docker inspect failed: {result.Error}");
    }

    /// <summary>A command inside a running service.</summary>
    public override Task<CommandResult> ExecAsync(
        string service,
        IEnumerable<string> command,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? input = null) =>
        CommandLine.RunAsync(
            "docker",
            ComposeArguments(["exec", "-T", Database.Service(service), .. command]),
            _environment,
            timeout,
            cancellationToken,
            input);

    /// <summary>
    /// Runs SQL in the database container (schema owner on PostgreSQL, <c>sa</c> on SQL Server) and returns the
    /// rows, columns separated by <c>|</c>.
    /// </summary>
    public override async Task<IReadOnlyList<string[]>> QueryAsync(
        string sql, CancellationToken cancellationToken, int connectSeconds = 30)
    {
        var result = await ExecAsync(
            "db",
            Database.QueryCommand(sql, connectSeconds),
            TimeSpan.FromSeconds(90),
            cancellationToken);
        if (result.ExitCode != 0)
        {
            // sqlcmd writes its errors to the standard output.
            throw new InvalidOperationException($"The query failed: {result.Error} {result.Output}");
        }

        return
        [
            .. result.Output.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0)
                .Select(line => line.Split('|')),
        ];
    }

    /// <summary>The active instance row of each instance name: name to instance ID.</summary>
    public override async Task<IReadOnlyDictionary<string, string>> ActiveInstancesAsync(CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(
            $"select {Database.InstanceName}, {Database.InstanceId("instance_id")} from mcptasks.instances where state = 'active'",
            cancellationToken);
        return rows.ToDictionary(r => r[0], r => r[1]);
    }

    /// <summary>Keeps the logs in the scenario directory and removes the containers, network and volume.</summary>
    public override async ValueTask DisposeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await ReportUnsuccessfulTasksAsync(limit.Token);

        try
        {
            await ReportServerImageAsync(limit.Token);
            var logs = await ComposeAsync(["logs", "--no-color"], limit.Token);
            await File.WriteAllTextAsync(Path.Combine(Report.Directory, "compose.log"), logs.Output, limit.Token);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or IOException)
        {
            Report.Line($"Could not keep the logs: {exception.Message}");
        }

        await DownAsync(limit.Token);
        Report.Line("Deployment removed with its volume.");
    }

    /// <summary>Which image app1 actually ran, and when it was built.</summary>
    private async Task ReportServerImageAsync(CancellationToken cancellationToken)
    {
        var container = (await ComposeAsync(["ps", "-a", "-q", Database.Service("app1")], cancellationToken)).Output.Trim();
        if (container.Length == 0)
        {
            return;
        }

        var image = await CommandLine.RunAsync(
            "docker", ["inspect", "-f", "{{.Image}}", container], null, TimeSpan.FromMinutes(1), cancellationToken);
        var created = await CommandLine.RunAsync(
            "docker", ["image", "inspect", "-f", "{{.Created}}", image.Output.Trim()], null, TimeSpan.FromMinutes(1), cancellationToken);
        Report.Line($"app1 ran image {image.Output.Trim()} ({_environment["MCPTASKS_SERVER_IMAGE"]}), created {created.Output.Trim()}.");
    }

    private static string Setting(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

    private Uri AppUri(string variable) => new($"http://127.0.0.1:{_environment[variable]}");

    private async Task DownAsync(CancellationToken cancellationToken)
    {
        // A paused container cannot be stopped; unpause fails harmlessly when nothing is paused.
        await CommandLine.RunAsync("docker", ComposeArguments(["unpause"]), _environment, TimeSpan.FromMinutes(1), cancellationToken);
        await ComposeAsync(["down", "--volumes", "--remove-orphans", "--timeout", "1"], cancellationToken);
    }

    private async Task BuildOnceAsync(CancellationToken cancellationToken)
    {
        await BuildGate.WaitAsync(cancellationToken);
        try
        {
            if (!s_built)
            {
                var result = await ComposeAsync(["build", Database.Service("migrate")], cancellationToken);
                await File.WriteAllTextAsync(
                    Path.Combine(Report.Directory, "build.log"), result.Output + result.Error, cancellationToken);
                s_built = true;
            }
        }
        finally
        {
            BuildGate.Release();
        }
    }

    private List<string> ComposeArguments(IEnumerable<string> command) =>
        ["compose", "-f", _composeFile, "-p", ProjectName, "--profile", Database.Name, .. command];

    private async Task<CommandResult> ComposeAsync(string[] command, CancellationToken cancellationToken)
    {
        var result = await CommandLine.RunAsync(
            "docker", ComposeArguments(command), _environment, TimeSpan.FromMinutes(15), cancellationToken);
        Assert.True(
            result.ExitCode == 0,
            $"docker compose {string.Join(' ', command)} exited {result.ExitCode}: {result.Error}");
        return result;
    }
}
