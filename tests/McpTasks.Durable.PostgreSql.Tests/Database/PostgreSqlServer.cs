using McpTasks.Durable.Hosting.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;

namespace McpTasks.Durable.PostgreSql.Tests.Database;

/// <summary>
/// One PostgreSQL container per test class, removed with it. Each test takes its own database. The
/// image is <c>postgres:17</c>, or the value of <c>MCPTASKS_POSTGRES_IMAGE</c> (PG-001).
/// </summary>
public class PostgreSqlServer : IAsyncLifetime
{
    private const string Template = "mcptasks_template";
    private const string AppPassword = "app-password";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private PostgreSqlContainer _container = null!;
    private bool _templateReady;
    private int _databases;

    public static string DefaultImage =>
        Environment.GetEnvironmentVariable("MCPTASKS_POSTGRES_IMAGE") ?? "postgres:17";

    protected virtual string Image => DefaultImage;

    public async ValueTask InitializeAsync()
    {
        _container = new PostgreSqlBuilder(Image)
            .WithCommand("-c", "max_connections=500", "-c", "max_prepared_transactions=5")
            .Build();
        await _container.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await _container.DisposeAsync();
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A connection string of the container's administrator (a superuser).</summary>
    public string Admin(string database) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = database,
            IncludeErrorDetail = true,
        }.ConnectionString;

    /// <summary>A new database without the schema.</summary>
    public async Task<TestDatabase> CreateEmptyDatabaseAsync() => await CreateAsync(template: null);

    /// <summary>A new database with the schema applied; <c>mcptasks_app</c> can log in.</summary>
    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        await _gate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            if (!_templateReady)
            {
                await using (var admin = await Probe.OpenAsync(Admin("postgres")))
                {
                    await admin.ExecuteAsync($"CREATE DATABASE {Template}");
                }

                var migrate = new NpgsqlConnectionStringBuilder(Admin(Template)) { Pooling = false };
                var exitCode = await MigrateAsync(migrate.ConnectionString);
                Assert.Equal(0, exitCode);
                await AllowApplicationLoginAsync();
                _templateReady = true;
            }
        }
        finally
        {
            _gate.Release();
        }

        return await CreateAsync(Template);
    }

    public async Task AllowApplicationLoginAsync()
    {
        await using var admin = await Probe.OpenAsync(Admin("postgres"));
        await admin.ExecuteAsync($"ALTER ROLE mcptasks_app LOGIN PASSWORD '{AppPassword}'");
    }

    /// <summary>Runs the server's <c>migrate</c> command (HST-036) and returns its exit code.</summary>
    public static async Task<int?> MigrateAsync(
        string connectionString, Action<DurableTasksOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddMcpServer().WithDurableTasks(options =>
        {
            options.UsePostgreSql(connectionString);
            configure?.Invoke(options);
        });
        using var host = builder.Build();
        return await host.RunDurableTasksCommandAsync(["migrate"], TestContext.Current.CancellationToken);
    }

    private async Task<TestDatabase> CreateAsync(string? template)
    {
        var name = $"test_{Interlocked.Increment(ref _databases)}";
        await using var admin = await Probe.OpenAsync(Admin("postgres"));
        await admin.ExecuteAsync(
            $"CREATE DATABASE {name}" + (template is null ? string.Empty : $" TEMPLATE {template}"));

        var app = new NpgsqlConnectionStringBuilder(Admin(name))
        {
            Username = "mcptasks_app",
            Password = AppPassword,
        };
        return new TestDatabase(name, Admin(name), app.ConnectionString);
    }
}

/// <summary>One database: the administrator's and the application role's connection strings.</summary>
public sealed record TestDatabase(string Name, string Admin, string App);
