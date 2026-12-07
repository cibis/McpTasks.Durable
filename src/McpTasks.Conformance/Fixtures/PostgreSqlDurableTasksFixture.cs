using System.Globalization;
using System.Security.Cryptography;
using McpTasks.Durable.Hosting.Contracts;
using Testcontainers.PostgreSql;
using Xunit;

namespace McpTasks.Conformance;

/// <summary>
/// McpTasks on a PostgreSQL container: the schema is applied by the <c>migrate</c> command with the
/// container's administrator, and each instance logs in as <c>mcptasks_app</c> through its own
/// in-process TCP forwarder. A derived class only selects the provider.
/// </summary>
public abstract class PostgreSqlDurableTasksFixture : DurableTasksFixture
{
    private const string Database = "mcptasks";
    private const string ApplicationRole = "mcptasks_app";

    private readonly InstanceForwarders _forwarders = new();
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private PostgreSqlContainer? _container;

    /// <summary>The container image.</summary>
    protected virtual string Image => "postgres:17";

    private PostgreSqlContainer Container =>
        _container ?? throw new InvalidOperationException("The fixture has not been initialized.");

    /// <inheritdoc />
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var cancellationToken = TestContext.Current.CancellationToken;

        _container = new PostgreSqlBuilder(Image)
            .WithDatabase(Database)
            .WithUsername("postgres")
            .WithPassword(_password)
            .Build();
        await _container.StartAsync(cancellationToken);

        var administrator = _container.GetConnectionString();
        await ApplySchemaAsync(options => UseProvider(options, administrator), cancellationToken);

        // The scripts create the role without a login (PG-004).
        await ExecuteAsync($"ALTER ROLE {ApplicationRole} WITH LOGIN PASSWORD '{_password}';", cancellationToken);
    }

    /// <inheritdoc />
    public override async ValueTask ResetAsync(CancellationToken cancellationToken)
    {
        _forwarders.CloseAll();
        await ExecuteAsync(
            "TRUNCATE TABLE mcptasks.input_requests, mcptasks.active_tasks, mcptasks.finished_tasks, mcptasks.instances;",
            cancellationToken);
    }

    /// <inheritdoc />
    public override ValueTask CrashAsync(ConformanceInstance instance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);

        _forwarders.CutOff(instance.Name);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        _forwarders.CloseAll();
        if (_container is not null)
        {
            await _container.DisposeAsync();
            _container = null;
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Selects the PostgreSQL provider, e.g. <c>options.UsePostgreSql(connectionString)</c>.</summary>
    /// <param name="options">The options of an instance, or of the schema command.</param>
    /// <param name="connectionString">The connection string to use.</param>
    protected abstract void UseProvider(DurableTasksOptions options, string connectionString);

    /// <inheritdoc />
    protected sealed override void ConfigureProvider(DurableTasksOptions options, ConformanceInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var port = _forwarders.PortFor(
            instance.Name, Container.Hostname, Container.GetMappedPublicPort(PostgreSqlBuilder.PostgreSqlPort));
        UseProvider(
            options,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Host=127.0.0.1;Port={port};Database={Database};Username={ApplicationRole};Password={_password}"));
    }

    private async Task ExecuteAsync(string script, CancellationToken cancellationToken)
    {
        var result = await Container.ExecScriptAsync(script, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"A fixture script failed: {result.Stderr}");
        }
    }
}
