using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(McpTasks.AuthenticatedSample.Tests.Infrastructure.AuthSampleHost))]

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>
/// Assembly fixture: one PostgreSQL container, one local issuer, the schema migrated, and one
/// serving process (Production, an allowed origin) shared by the classes that need that
/// configuration. Short-lived processes for refusals and other settings are started from here.
/// </summary>
public sealed class AuthSampleHost : IAsyncLifetime
{
    public const string AllowedOrigin = "https://app.example.com";

    private const string AppPassword = "app-password";

    private PostgreSqlContainer _container = null!;
    private SampleProcess? _server;
    private string _ownerConnection = string.Empty;

    public LocalIssuer Issuer { get; } = new();

    public string AppConnection { get; private set; } = string.Empty;

    public Uri BaseUri { get; private set; } = null!;

    public SampleProcess Server => _server!;

    public static string ResourceUrl(int port) => $"http://127.0.0.1:{port}/mcp";

    /// <summary>
    /// True when MCPTASKS_SERVICEBUS_NAMESPACE is set: the run is the Azure variant, only the broker-mode tests
    /// (Broker=Real) run, against one external Azure SQL database; no container and no child-process server start.
    /// </summary>
    public static bool AzureMode => Infrastructure.BrokerCluster.IsReal;

    /// <summary>The server that most classes talk to: the child process of polling mode.</summary>
    public SampleTarget Target => new(BaseUri, Issuer, () => _server?.Tail() ?? string.Empty);

    public async ValueTask InitializeAsync()
    {
        await Issuer.StartAsync();
        if (AzureMode)
        {
            return;
        }

        _container = new PostgreSqlBuilder("postgres:17")
            .WithName($"mcptasks-authsample-{Guid.NewGuid():N}")
            .Build();
        await _container.StartAsync();

        var host = _container.Hostname;
        var port = _container.GetMappedPublicPort(5432);
        var exec = await _container.ExecAsync(["psql", "-U", "postgres", "-c", "CREATE DATABASE authsample"]);
        Assert.True(exec.ExitCode == 0, exec.Stderr);
        _ownerConnection = $"Host={host};Port={port};Database=authsample;Username=postgres;Password=postgres;Pooling=false";
        AppConnection = $"Host={host};Port={port};Database=authsample;Username=mcptasks_app;Password={AppPassword}";

        // REF-016, REF-024: migrate needs no Authentication key.
        using (var migrate = SampleProcess.Start(Environment(_ownerConnection), "migrate"))
        {
            var code = await migrate.WaitForExitCodeAsync(TimeSpan.FromMinutes(2));
            Assert.True(code == 0, $"migrate exit code {code}:\n{migrate.Output}");
        }

        exec = await _container.ExecAsync(
            ["psql", "-U", "postgres", "-d", "authsample", "-c", $"ALTER ROLE mcptasks_app LOGIN PASSWORD '{AppPassword}'"]);
        Assert.True(exec.ExitCode == 0, exec.Stderr);

        var servingPort = SampleProcess.FreePort();
        BaseUri = new Uri($"http://127.0.0.1:{servingPort}");
        _server = SampleProcess.Start(ServingEnvironment(servingPort, allowedOrigin: AllowedOrigin));
        await WaitReadyAsync(_server, BaseUri);
    }

    public async ValueTask DisposeAsync()
    {
        _server?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        await Issuer.DisposeAsync();
    }

    /// <summary>The environment of a command that needs only the database.</summary>
    public static Dictionary<string, string?> Environment(string connection) => new()
    {
        ["ConnectionStrings__Tasks"] = connection,
        ["Tasks__Provider"] = "postgresql",
        ["ASPNETCORE_ENVIRONMENT"] = "Production",
        ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{SampleProcess.FreePort()}",
    };

    /// <summary>A complete valid serving configuration on a loopback port.</summary>
    public Dictionary<string, string?> ServingEnvironment(int port, string? allowedOrigin = null)
    {
        var env = Environment(AppConnection);
        env["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        env["Authentication__Authority"] = Issuer.Authority;
        env["Authentication__Audience"] = Issuer.Audience;
        env["Authentication__ResourceUrl"] = ResourceUrl(port);
        env["Authentication__RequireHttpsMetadata"] = "false";
        if (allowedOrigin is not null)
        {
            env["Authentication__AllowedOrigins__0"] = allowedOrigin;
        }

        return env;
    }

    /// <summary>Starts a serving process and waits until it is ready; the caller disposes it.</summary>
    public async Task<(SampleProcess Process, Uri BaseUri)> StartServingAsync(Action<Dictionary<string, string?>>? change = null)
    {
        var connection = await NewDatabaseAsync();
        var port = SampleProcess.FreePort();
        var env = ServingEnvironment(port);
        env["ConnectionStrings__Tasks"] = connection;
        change?.Invoke(env);
        var process = SampleProcess.Start(env);
        var uri = new Uri($"http://127.0.0.1:{port}");
        try
        {
            await WaitReadyAsync(process, uri);
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return (process, uri);
    }

    /// <summary>
    /// A migrated database of its own in the container, returned as the application's connection string. A process
    /// killed on disposal without releasing its lease would, in the shared database, stay a registered instance for
    /// 90 s (CTL-011), could claim the shared server's tasks and, as the lowest instance_id, block the reaper
    /// (CTL-030), failing them as lost (CTL-033, CTL-037).
    /// </summary>
    public async Task<string> NewDatabaseAsync()
    {
        var database = "authsample_" + Guid.NewGuid().ToString("N")[..12];
        var exec = await _container.ExecAsync(["psql", "-U", "postgres", "-c", $"CREATE DATABASE {database}"]);
        Assert.True(exec.ExitCode == 0, exec.Stderr);
        var host = _container.Hostname;
        var mapped = _container.GetMappedPublicPort(5432);
        using (var migrate = SampleProcess.Start(
            Environment($"Host={host};Port={mapped};Database={database};Username=postgres;Password=postgres;Pooling=false"), "migrate"))
        {
            var code = await migrate.WaitForExitCodeAsync(TimeSpan.FromMinutes(2));
            Assert.True(code == 0, $"migrate exit code {code}:\n{migrate.Output}");
        }

        return $"Host={host};Port={mapped};Database={database};Username=mcptasks_app;Password={AppPassword}";
    }

    public static async Task WaitReadyAsync(SampleProcess process, Uri baseUri)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"The sample exited before it was ready:\n{process.Output}");
            }

            try
            {
                using var response = await http.GetAsync(new Uri(baseUri, "/health/ready"));
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // not listening yet
            }
            catch (TaskCanceledException)
            {
                // slow answer
            }

            await Task.Delay(500);
        }

        throw new TimeoutException($"/health/ready did not answer 200 in time:\n{process.Output}");
    }
}
