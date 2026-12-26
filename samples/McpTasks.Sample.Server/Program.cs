using McpTasks.Durable.AzureServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.PostgreSql;
using McpTasks.Durable.SqlServer;
using McpTasks.Sample.Server;
using Azure.Monitor.OpenTelemetry.Exporter;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

// REF-002: the reference server. The same executable serves, migrates and runs preStop.
var builder = WebApplication.CreateBuilder(args);

var sample = builder.Configuration.GetSection("Sample").Get<SampleOptions>() ?? new SampleOptions();
var instance = new SampleInstance(
    !string.IsNullOrWhiteSpace(sample.InstanceName)
        ? sample.InstanceName
        : Environment.GetEnvironmentVariable("CONTAINER_APP_REPLICA_NAME") is { Length: > 0 } replica
            ? replica
            : Environment.MachineName);
builder.Services.AddSingleton(instance);

// REF-013, REF-040: the database is chosen by configuration.
var provider = builder.Configuration["Tasks:Provider"] ?? "postgresql";
var sqlServer = string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase);
if (!sqlServer && !string.Equals(provider, "postgresql", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        $"Tasks:Provider '{provider}' is not supported by this sample. Use 'postgresql' or 'sqlserver'.");
}

// REF-043: the optional database wait is checked at startup.
if (sample.DatabaseWaitSeconds is < 0 or > 600)
{
    throw new InvalidOperationException(
        $"Sample:DatabaseWaitSeconds is {sample.DatabaseWaitSeconds}; it must be between 0 and 600.");
}

if (sample.DatabaseWaitSeconds > 0 && !sqlServer)
{
    throw new InvalidOperationException(
        "Sample:DatabaseWaitSeconds is for SQL Server only (Tasks:Provider=sqlserver). Set it to 0 for PostgreSQL.");
}

// REF-040: the optional Service Bus broker replaces the polling between instances. It signs in
// with the managed identity or the developer's own sign-in.
var serviceBusNamespace = builder.Configuration["ServiceBus:Namespace"];
if (!string.IsNullOrWhiteSpace(serviceBusNamespace))
{
    // Blank or unset queue names keep the defaults `work` and `signals`.
    var workQueue = builder.Configuration["ServiceBus:WorkQueueName"];
    var signalQueue = builder.Configuration["ServiceBus:SignalQueueName"];
    builder.Services.AddMcpTasksAzureServiceBus(
        serviceBusNamespace.Trim(),
        AzureIdentity.Credential(builder.Configuration),
        o =>
        {
            if (!string.IsNullOrWhiteSpace(workQueue))
            {
                o.WorkQueueName = workQueue.Trim();
            }

            if (!string.IsNullOrWhiteSpace(signalQueue))
            {
                o.SignalQueueName = signalQueue.Trim();
            }
        });
}

// REF-046, REF-049: the optional busy marker. Hosted services start only in app.RunAsync, which
// migrate and prestop never reach, so the marker runs only when the server serves.
if (!string.IsNullOrWhiteSpace(sample.BusyMarker.StorageAccount))
{
    var markerAccount = sample.BusyMarker.StorageAccount.Trim();
    var markerQueue = string.IsNullOrWhiteSpace(sample.BusyMarker.QueueName) ? "busy" : sample.BusyMarker.QueueName.Trim();
    if (!System.Text.RegularExpressions.Regex.IsMatch(markerAccount, "^[a-z0-9]{3,24}$"))
    {
        throw new InvalidOperationException(
            $"Sample:BusyMarker:StorageAccount '{markerAccount}' is not a storage account name: use 3 to 24 lowercase letters and digits.");
    }

    if (markerQueue.Length is < 3 or > 63
        || !System.Text.RegularExpressions.Regex.IsMatch(markerQueue, "^[a-z0-9]+(-[a-z0-9]+)*$"))
    {
        throw new InvalidOperationException(
            $"Sample:BusyMarker:QueueName '{markerQueue}' is not a queue name: use 3 to 63 lowercase letters, digits and single dashes.");
    }

    var markerClient = new Azure.Storage.Queues.QueueClient(
        new Uri($"https://{markerAccount}.queue.core.windows.net/{markerQueue}"),
        AzureIdentity.Credential(builder.Configuration));
    builder.Services.AddSingleton(markerClient);
    builder.Services.AddHostedService<BusyMarkerService>();
}

builder.Services
    .AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<SampleTools>()
    .WithDurableTasks(o =>
    {
        o.InstanceLabels.TryAdd("name", instance.Name);

        // Stored requests are encrypted with the key ring below.
        o.UseDataProtection();

        // Every other option binds from the Tasks section inside the library.
        var connectionString = RequiredConnectionString(builder.Configuration);
        var control = builder.Configuration.GetConnectionString("TasksControl");
        var hasControl = !string.IsNullOrWhiteSpace(control);
        if (sqlServer)
        {
            // One connection string only: the library derives the control connections from it.
            if (hasControl)
            {
                throw new InvalidOperationException(
                    "ConnectionStrings:TasksControl is for PostgreSQL only. Remove it.");
            }

            o.UseSqlServer(connectionString);
        }
        else if (hasControl)
        {
            // The main pool may go through PgBouncer; the control connections must be direct.
            o.UsePostgreSql(connectionString, control!);
        }
        else
        {
            o.UsePostgreSql(connectionString);
        }
    });

// The host must wait at least as long as the grace period the library drains within. Read from
// configuration: resolving the library's options here would validate them before a command runs.
var gracePeriod = builder.Configuration.GetValue("Tasks:TerminationGracePeriodSeconds", 30);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(Math.Max(gracePeriod, 0)));

// One key ring, in the task database, and one application name for every instance: any instance
// must be able to decrypt a request another one stored.
// REF-026: optionally wrapped with an Azure Key Vault key; a malformed key id stops the start (REF-027).
var dataProtection = builder.Services.AddDataProtection().SetApplicationName(sample.DataProtectionApplicationName);
var keysProtected = KeyRingProtection.Apply(dataProtection, builder.Configuration);
builder.Services.AddSingleton<IKeyRingStore>(services =>
{
    var connectionString = RequiredConnectionString(services.GetRequiredService<IConfiguration>());
    return sqlServer
        ? DatabaseKeyRing.SqlServer(connectionString)
        : DatabaseKeyRing.PostgreSql(connectionString);
});
builder.Services
    .AddOptions<KeyManagementOptions>()
    .Configure<IKeyRingStore>((o, keyRing) => o.XmlRepository = keyRing);

if (sample.TrustOwnerHeader)
{
    // For tests and local use only: the caller says who it is.
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton<IMcpTaskOwnerResolver, HeaderOwnerResolver>();
}

builder.Services.AddSingleton<IMcpTaskTerminalCallback, TerminalTaskLogger>();

// REF-041: optional export of the library's metrics and traces. Each exporter is added only when its
// setting is non-blank; with neither set, OpenTelemetry is not registered and nothing changes.
var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
var appInsights = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
var exportOtlp = !string.IsNullOrWhiteSpace(otlpEndpoint);
var exportAzureMonitor = !string.IsNullOrWhiteSpace(appInsights);
if (exportOtlp || exportAzureMonitor)
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(r => r
            .AddService("mcp-server", serviceInstanceId: instance.Name))
        .WithMetrics(m =>
        {
            m.AddMeter("McpTasks");
            if (exportOtlp)
            {
                m.AddOtlpExporter();
            }

            if (exportAzureMonitor)
            {
                m.AddAzureMonitorMetricExporter(o => o.ConnectionString = appInsights!.Trim());
            }
        })
        .WithTracing(t =>
        {
            t.AddSource("McpTasks");
            if (exportOtlp)
            {
                t.AddOtlpExporter();
            }

            if (exportAzureMonitor)
            {
                t.AddAzureMonitorTraceExporter(o => o.ConnectionString = appInsights!.Trim());
            }
        });
}

if (sample.ExposeMetrics)
{
    builder.Services.AddSingleton<MetricsSnapshot>();
}

// await using: the log of a failed command is written before the process exits.
await using var app = builder.Build();

if (await app.RunDurableTasksCommandAsync(args) is { } exitCode)
{
    if (exitCode == 0 && args[0] == "migrate")
    {
        exitCode = await KeyRingMigration.RunAsync(app.Services);
    }

    return exitCode;
}

// REF-043: optional wait for a resuming SQL Server database, only when about to serve.
if (sample.DatabaseWaitSeconds > 0)
{
    var waitConnectionString = RequiredConnectionString(app.Configuration);
    await DatabaseWait.RunAsync(
        async ct =>
        {
            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(waitConnectionString);
            await connection.OpenAsync(ct);
        },
        TimeSpan.FromSeconds(sample.DatabaseWaitSeconds),
        TimeProvider.System,
        app.Logger,
        app.Lifetime.ApplicationStopping);
}

if (!keysProtected && !app.Environment.IsDevelopment())
{
    app.Logger.KeyRingNotProtected(); // REF-028
}

if (!sample.TrustOwnerHeader)
{
    app.Logger.NoAuthentication();
}

MapHealth("/health/live", "live");
MapHealth("/health/ready", "ready");
MapHealth("/health/startup", "startup");
app.MapMcp("/mcp");

if (sample.ExposeMetrics)
{
    // Resolved now so that it listens from the start.
    var metrics = app.Services.GetRequiredService<MetricsSnapshot>();
    app.MapGet("/sample/metrics", () => Results.Json(metrics.Read()));
}

await app.RunAsync();
return 0;

void MapHealth(string path, string tag) =>
    app.MapHealthChecks(path, new() { Predicate = check => check.Tags.Contains(tag) });

static string RequiredConnectionString(IConfiguration configuration) =>
    configuration.GetConnectionString("Tasks") is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException("Set the connection string ConnectionStrings:Tasks.");
