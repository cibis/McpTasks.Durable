using McpTasks.Durable.AzureServiceBus;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.PostgreSql;
using McpTasks.Durable.SqlServer;
using McpTasks.Sample.Authenticated;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

// REF-015: the same executable serves, migrates and runs preStop, like the sample server.
// The server verifies bearer tokens (REF-018 to REF-021); the library's default owner resolver
// takes the task owner from the verified `iss` and `sub` (REF-021).
var builder = WebApplication.CreateBuilder(args);

// The two commands need a database, not authentication.
var isCommand = args.Length > 0 && args[0] is "migrate" or "prestop";
AuthenticationSettings? settings = null;
if (!isCommand)
{
    // REF-016: no authority, audience or resource URL, no server.
    settings = AuthenticationSettings.Read(builder.Configuration);
}

// REF-024: the database is chosen by configuration, as in the sample server.
var provider = builder.Configuration["Tasks:Provider"] ?? "postgresql";
var sqlServer = string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase);
if (!sqlServer && !string.Equals(provider, "postgresql", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        $"Tasks:Provider '{provider}' is not supported by this sample. Use 'postgresql' or 'sqlserver'.");
}

// REF-040: the optional Service Bus broker. It signs in with the managed identity or the
// developer's own sign-in.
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

builder.Services
    .AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<AuthenticatedTools>()
    .WithDurableTasks(o =>
    {
        // Stored requests are encrypted with the key ring below.
        o.UseDataProtection();

        // REF-017: browser origins allowed on /mcp; none by default.
        foreach (var origin in builder.Configuration.GetSection("Authentication:AllowedOrigins").GetChildren())
        {
            if (origin.Value is not null)
            {
                o.AllowedOrigins.Add(origin.Value);
            }
        }

        // Every other option binds from the Tasks section inside the library.
        var connectionString = RequiredConnectionString(builder.Configuration);
        var control = builder.Configuration.GetConnectionString("TasksControl");
        var hasControl = !string.IsNullOrWhiteSpace(control);
        if (sqlServer)
        {
            if (hasControl)
            {
                throw new InvalidOperationException(
                    "ConnectionStrings:TasksControl is for PostgreSQL only. Remove it.");
            }

            o.UseSqlServer(connectionString);
        }
        else if (hasControl)
        {
            o.UsePostgreSql(connectionString, control!);
        }
        else
        {
            o.UsePostgreSql(connectionString);
        }
    });

var gracePeriod = builder.Configuration.GetValue("Tasks:TerminationGracePeriodSeconds", 30);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(Math.Max(gracePeriod, 0)));

// One key ring, in the task database, and one application name for every instance.
var applicationName = builder.Configuration["Sample:DataProtectionApplicationName"] is { Length: > 0 } name
    ? name
    : "mcp-tasks-sample-authenticated";
// REF-026: optionally wrapped with an Azure Key Vault key; a malformed key id stops the start (REF-027).
var dataProtection = builder.Services.AddDataProtection().SetApplicationName(applicationName);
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

if (settings is not null)
{
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options => ConfigureBearer(options, settings));

    // Fail closed: an endpoint that says nothing about authorization still needs a user.
    builder.Services.AddAuthorization(o =>
        o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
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

if (!keysProtected && !app.Environment.IsDevelopment())
{
    app.Logger.KeyRingNotProtected(); // REF-028
}

app.UseAuthentication();
app.UseAuthorization();

// REF-025: the only paths that need no token.
MapHealth("/health/live", "live");
MapHealth("/health/ready", "ready");
MapHealth("/health/startup", "startup");

// REF-019: protected resource metadata (RFC 9728).
var metadata = new Dictionary<string, object>
{
    ["resource"] = settings!.ResourceUrl,
    ["authorization_servers"] = new[] { settings.Authority },
    ["bearer_methods_supported"] = new[] { "header" },
};
if (settings.Scopes.Count > 0)
{
    metadata["scopes_supported"] = settings.Scopes.ToArray(); // REF-039
}
app.MapGet("/.well-known/oauth-protected-resource", () => Results.Json(metadata)).AllowAnonymous();

app.MapMcp("/mcp").RequireAuthorization();

await app.RunAsync();
return 0;

void MapHealth(string path, string tag) =>
    app.MapHealthChecks(path, new() { Predicate = check => check.Tags.Contains(tag) }).AllowAnonymous();

static void ConfigureBearer(JwtBearerOptions options, AuthenticationSettings settings)
{
    // REF-020: signature (keys from OIDC discovery), issuer (from discovery), audience, lifetime.
    options.Authority = settings.Authority;
    options.RequireHttpsMetadata = settings.RequireHttpsMetadata;

    // REF-033: how current the accepted signing keys are. Our own configuration manager, because the
    // library's last-known-good fallback (default on, 1 hour) would keep accepting a removed key.
    var metadataAddress = settings.Authority.TrimEnd('/') + "/.well-known/openid-configuration";
    options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
        metadataAddress,
        new OpenIdConnectConfigurationRetriever(),
        new HttpDocumentRetriever { RequireHttps = settings.RequireHttpsMetadata })
    {
        AutomaticRefreshInterval = TimeSpan.FromMinutes(settings.KeyRefreshIntervalMinutes),
        RefreshInterval = TimeSpan.FromSeconds(settings.UnknownKeyRefreshSeconds),
        UseLastKnownGoodConfiguration = false,
    };
    options.MapInboundClaims = false; // keep `iss` and `sub` as they are in the token
    options.SaveToken = false; // the token is never kept, so it cannot be passed on
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidAudience = settings.Audience,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        RequireSignedTokens = true,
        ValidateIssuerSigningKey = true,
        ClockSkew = TimeSpan.FromSeconds(settings.ClockSkewSeconds),
    };

    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = context =>
        {
            // A token without a subject names no one: refuse it.
            if (string.IsNullOrWhiteSpace(context.Principal?.FindFirst("sub")?.Value))
            {
                context.Fail("The token has no sub claim.");
            }

            return Task.CompletedTask;
        },
        OnChallenge = context =>
        {
            // REF-018: 401 with the metadata URL; error="invalid_token" only for a token that was presented.
            context.HandleResponse();
            var scope = settings.Scopes.Count > 0 ? $", scope=\"{string.Join(' ', settings.Scopes)}\"" : string.Empty; // REF-039
            var challenge = context.AuthenticateFailure is null
                ? $"Bearer resource_metadata=\"{settings.MetadataUrl}\"{scope}"
                : $"Bearer error=\"invalid_token\", resource_metadata=\"{settings.MetadataUrl}\"{scope}";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = challenge;
            return Task.CompletedTask;
        },
    };
}

static string RequiredConnectionString(IConfiguration configuration) =>
    configuration.GetConnectionString("Tasks") is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException("Set the connection string ConnectionStrings:Tasks.");

// REF-040: lets a test project host this entry point in process (WebApplicationFactory<Program>).
public partial class Program;
