using System.Text.RegularExpressions;
using Xunit;

namespace McpTasks.SystemTests.Infrastructure;

/// <summary>What a scenario may need a target to do. A target names why it cannot (<see cref="SystemTarget.Why"/>).</summary>
public enum Capability
{
    /// <summary>Lists the replicas (instances) of the deployment.</summary>
    ReplicaList,

    /// <summary>Ends one replica, gracefully.</summary>
    ReplicaStop,

    /// <summary>Ends one chosen replica abruptly, as <c>docker compose kill</c> does.</summary>
    ReplicaKill,

    /// <summary>Freezes one replica, as <c>docker compose pause</c> does.</summary>
    ReplicaPause,

    /// <summary>Restarts the revision.</summary>
    RevisionRestart,

    /// <summary>Sets the number of replicas.</summary>
    Scale,

    /// <summary>Sets server settings (<c>Tasks__*</c>) for a scenario.</summary>
    ServerSettings,

    /// <summary>Reads the task and instance tables.</summary>
    DatabaseRows,

    /// <summary>Judges from the log of each instance (Compose only: on Azure the task database is the only evidence).</summary>
    ServerLogs,

    /// <summary>Reads the metrics of one chosen instance.</summary>
    ReplicaMetrics,

    /// <summary>Holds the database away for 30 to 60 seconds.</summary>
    DatabaseOutage,

    /// <summary>Reads the statements one instance sent to the database.</summary>
    StatementLog,

    /// <summary>Limits the CPU of the database.</summary>
    DatabaseCpuLimit,

    /// <summary>Runs a competing workload inside the database.</summary>
    DatabaseLoad,
}

/// <summary>
/// Where the scenarios run: <c>compose</c> (default, Docker Compose on this machine) or <c>azure</c> (the sample
/// server on Azure Container Apps, docs/specs/cloud.md CLD-025). Selected by <c>MCPTASKS_SYSTEM_TARGET</c>.
/// </summary>
public abstract class SystemTarget
{
    public const string TargetVariable = "MCPTASKS_SYSTEM_TARGET";

    private static readonly Lazy<SystemTarget> CurrentTarget = new(() => From(Environment.GetEnvironmentVariable));

    /// <summary>The capabilities each scenario needs on a target; Compose has them all.</summary>
    private static readonly Dictionary<string, Capability[]> Needs = new()
    {
        ["CH-03"] = [Capability.ReplicaKill, Capability.ReplicaList, Capability.Scale, Capability.ServerSettings, Capability.DatabaseRows, Capability.ServerLogs],
        ["CH-04"] = [Capability.ReplicaPause, Capability.StatementLog, Capability.ReplicaList, Capability.Scale, Capability.DatabaseRows, Capability.ServerLogs],
        ["CH-06"] = [Capability.DatabaseOutage, Capability.ReplicaMetrics, Capability.ReplicaList, Capability.Scale, Capability.ServerSettings, Capability.DatabaseRows, Capability.ServerLogs],
        ["CH-15"] = [Capability.Scale, Capability.ReplicaList, Capability.ServerSettings, Capability.DatabaseRows],
        ["LT-L2"] = [Capability.DatabaseCpuLimit, Capability.DatabaseLoad, Capability.ReplicaMetrics, Capability.Scale, Capability.ReplicaList, Capability.DatabaseRows],
        ["LT-L3"] = [Capability.Scale, Capability.ReplicaList, Capability.ServerSettings, Capability.DatabaseRows],
    };

    public static SystemTarget Current => CurrentTarget.Value;

    public abstract string Name { get; }

    /// <summary>The numbers scenarios take from this target.</summary>
    public ScenarioLimits Limits => ScenarioLimits.For(this);

    /// <summary>Why the target cannot do this, or <see langword="null"/> when it can.</summary>
    public abstract string? Why(Capability capability);

    /// <summary>Reads the target from the environment; an unset or <c>compose</c> value is the Compose target.</summary>
    public static SystemTarget From(Func<string, string?> environment)
    {
        var name = environment(TargetVariable);
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Equals("compose", StringComparison.OrdinalIgnoreCase))
        {
            return new ComposeTarget();
        }

        return name.Trim().Equals("azure", StringComparison.OrdinalIgnoreCase)
            ? new AzureTarget(AzureSettings.From(environment))
            : throw new InvalidOperationException($"{TargetVariable} is '{name}'; it must be 'compose' or 'azure'.");
    }

    /// <summary>
    /// The reason a scenario is skipped on this target, naming the missing driver capabilities, or
    /// <see langword="null"/> when it runs.
    /// </summary>
    public string? SkipReason(string scenario, string provider)
    {
        if (this is ComposeTarget)
        {
            return null;
        }

        if (provider != "sqlserver")
        {
            return $"{scenario} on {provider}: the {Name} target runs the SQL Server variants only (Azure SQL Database).";
        }

        var missing = Needs[scenario]
            .Select(c => (Capability: c, Reason: Why(c)))
            .Where(m => m.Reason is not null)
            .ToList();
        return missing.Count == 0
            ? null
            : $"{scenario} is skipped on the {Name} target; missing driver capability: " +
              string.Join("; ", missing.Select(m => $"{m.Capability} ({m.Reason})"));
    }

    /// <summary>Skips the running test (xUnit v3 dynamic skip) when the target cannot run the scenario.</summary>
    public static void RequireSupported(string scenario, string provider)
    {
        if (Current.SkipReason(scenario, provider) is { } reason)
        {
            Assert.Skip(reason);
        }
    }
}

/// <summary>Docker Compose on this machine: everything the scenarios need.</summary>
public sealed class ComposeTarget : SystemTarget
{
    public override string Name => "compose";

    public override string? Why(Capability capability) => null;
}

/// <summary>
/// The sample server on Azure Container Apps. What its driver cannot do is named here and listed in
/// the "Azure gaps" table of this project's CLAUDE.md.
/// </summary>
public sealed class AzureTarget(AzureSettings settings) : SystemTarget
{
    public AzureSettings Settings { get; } = settings;

    public override string Name => "azure";

    public override string? Why(Capability capability) => capability switch
    {
        Capability.ReplicaKill =>
            "no az command ends one chosen replica abruptly: 'az containerapp replica' only lists and shows, scale-in " +
            "and revision restart send SIGTERM so the instance drains instead of dying (no instance_dead), and exec " +
            "cannot kill the container's PID 1",
        Capability.ReplicaPause => "no az command freezes a replica; there is no equivalent of docker pause",
        Capability.DatabaseOutage =>
            "nothing holds Azure SQL away for 30-60 s: a firewall rule does not cut open connections and " +
            "'az sql db failover' lasts seconds",
        Capability.StatementLog =>
            "the statements of one instance are not readable: no Toxiproxy in front of Azure SQL and no database log file",
        Capability.DatabaseCpuLimit => "Azure SQL has no CPU limit to set from the harness; it needs a revision or tier with less CPU",
        Capability.DatabaseLoad => "no competing workload can run inside Azure SQL; it needs a load client job",
        Capability.ReplicaMetrics =>
            "/sample/metrics of one chosen replica is not reachable: the ingress answers from any replica",
        Capability.ServerLogs =>
            "the scenario judges from the server's log lines, and on the azure target the task database is the only evidence",
        _ => null,
    };
}

/// <summary>The environment contract of CLD-025.</summary>
public sealed partial class AzureSettings
{
    public const string ResourceGroupVariable = "MCPTASKS_AZURE_RESOURCE_GROUP";
    public const string AppNameVariable = "MCPTASKS_AZURE_APP_NAME";
    public const string BaseUrlVariable = "MCPTASKS_AZURE_BASE_URL";
    public const string ConnectionVariable = "MCPTASKS_SQLSERVER_CONNECTION";

    public AzureSettings(string resourceGroup, string appName, Uri baseUrl, string connection)
    {
        ResourceGroup = Name(resourceGroup, ResourceGroupVariable);
        AppName = Name(appName, AppNameVariable);
        BaseUrl = baseUrl;
        Connection = connection;
    }

    public string ResourceGroup { get; }

    public string AppName { get; }

    public Uri BaseUrl { get; }

    /// <summary>Admin connection string of the run's <c>system</c> database. A secret: never logged, never in an argument.</summary>
    public string Connection { get; }

    public static AzureSettings From(Func<string, string?> environment)
    {
        string? Get(string name) => environment(name) is { Length: > 0 } value ? value : null;

        var missing = new[] { ResourceGroupVariable, AppNameVariable, BaseUrlVariable, ConnectionVariable }
            .Where(n => Get(n) is null)
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"{SystemTarget.TargetVariable}=azure needs these variables, which are not set: {string.Join(", ", missing)}.");
        }

        if (!Uri.TryCreate(Get(BaseUrlVariable), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException($"{BaseUrlVariable} must be the app's absolute https URL.");
        }

        return new AzureSettings(Get(ResourceGroupVariable)!, Get(AppNameVariable)!, url, Get(ConnectionVariable)!);
    }

    /// <summary>Never includes the connection string.</summary>
    public override string ToString() => $"{ResourceGroup}/{AppName} at {BaseUrl.Host}";

    /// <summary>Names go into command lines, so only the characters of Azure names are accepted.</summary>
    private static string Name(string value, string variable) =>
        NamePattern().IsMatch(value)
            ? value
            : throw new InvalidOperationException($"{variable} holds characters that are not valid in an Azure name.");

    [GeneratedRegex(@"^[A-Za-z0-9._()-]{1,90}$")]
    private static partial Regex NamePattern();
}
