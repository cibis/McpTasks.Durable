# Conformance contracts — the fixture API

Owner: `conformance`. What provider test projects and external store authors implement or derive
from, all public, in namespace `McpTasks.Conformance`. The full public surface, test methods
included, is in `../PublicAPI.*.txt`. Requirements: `docs/specs/conformance.md`.

## How the suite tests (CNF-001)

`IMcpTaskStore` has no owner parameter and no queue, and the library does not expose its store
(DD-9). So the suite never calls a store. It builds server pipelines, one host per instance, and
asserts through MCP requests to them and through tools of its own.

| The suite does | The fixture does |
|---|---|
| builds and starts each instance's host, adds its tools, connects MCP clients | registers the store under test on the instance's MCP builder |
| names the caller of each client (issuer and subject) | gives that caller to the store (`ConformanceCaller.Of`) |
| calls reset before each test, with no instance running | removes all stored tasks and instances |
| starts a second instance if the fixture allows it | says whether instances share their stored state |

An instance is an ASP.NET Core host with stateless Streamable HTTP on a loopback port, and the suite's
clients speak protocol revision 2026-07-28. The caller of a request is the `iss` and `sub` claims of
its user, which is also what `MessageContext.User` holds. Before using an instance the suite waits until
the health checks tagged `ready` are healthy, if any are registered.

The suite expects of any store: `tasks/get`, `tasks/update` and `tasks/cancel` of a task that is
missing, expired or another caller's fail with the same error; `tasks/update` and `tasks/cancel` of a
task the caller can read are acknowledged, also when they change nothing. Every test fails when a
reply, or the error of a task, carries a code from `-32099` to `-32020` other than `-32020`, `-32021`
and `-32022` (CNF-010).

What only McpTasks is held to, such as the refusal of answers that do not fit their request (PRO-034),
`subscriptions/listen` (PRO-070) and the MCP transport rules (CNF-009), is in
`DurableTasksConformanceTests`.

## Types

```csharp
// One server instance the suite starts. Name is unique within a test.
public sealed record ConformanceInstance(string Name, TimeSpan TaskTtl, int MaxConcurrentTasks);

// The caller the suite named for the client that sent this request.
public static class ConformanceCaller
{
    public static McpTaskOwner Of(MessageContext context);
}

// Any IMcpTaskStore.
public abstract class McpTaskStoreFixture : IAsyncLifetime
{
    public virtual ValueTask InitializeAsync();   // once per test class
    public virtual ValueTask DisposeAsync();

    // Register the store under test, and whatever tells it the caller. Called once per instance.
    // The suite has added its tools and the transport.
    public abstract void ConfigureServer(IMcpServerBuilder server, ConformanceInstance instance);

    public abstract ValueTask ResetAsync(CancellationToken cancellationToken);

    public virtual bool SupportsSecondInstance => false;
}

// McpTasks with any provider. Registers WithDurableTasks, an IMcpTaskOwnerResolver that returns
// ConformanceCaller.Of, and by default request protection: UseDataProtection() with a Data Protection
// key ring and application name shared by the fixture's instances (the encrypted request path).
// Your own fixture: with no protector nothing extra is needed; with UseDataProtection() it needs
// AddDataProtection(), one shared key ring and the same application name on every instance.
public abstract class DurableTasksFixture : McpTaskStoreFixture
{
    // Default true. Return false to run without a protector: no key ring, no UseDataProtection().
    protected virtual bool UseRequestProtection { get; }

    public sealed override void ConfigureServer(IMcpServerBuilder server, ConformanceInstance instance);
    public sealed override bool SupportsSecondInstance => true;

    // Select the provider for this instance, e.g. options.UsePostgreSql(...).
    protected abstract void ConfigureProvider(DurableTasksOptions options, ConformanceInstance instance);

    // Runs after the suite's timers and before ConfigureProvider. Change timers here.
    protected virtual void ConfigureOptions(DurableTasksOptions options);

    // Register extra services for this instance, e.g. an IMcpTaskSignalBroker (broker mode,
    // HST-045, HST-046). Called once per instance, after WithDurableTasks. Default: nothing (CNF-014).
    protected virtual void ConfigureServices(IServiceCollection services, ConformanceInstance instance);

    // Cut this instance off from the database until the next reset. Its process stays alive.
    public abstract ValueTask CrashAsync(ConformanceInstance instance, CancellationToken cancellationToken);

    // Text describing stored state and database sessions, appended to the failure message of the
    // crash tests. Default: empty. The SQL Server fixture overrides it.
    public virtual ValueTask<string> DescribeStateAsync(CancellationToken cancellationToken);

    // Run the server's `migrate` command (HST-036) with this provider selection; throws if it fails.
    protected ValueTask ApplySchemaAsync(
        Action<DurableTasksOptions> useProvider, CancellationToken cancellationToken);
}

// The shipped container fixtures (CNF-004). They implement everything but the provider call.
public abstract class PostgreSqlDurableTasksFixture : DurableTasksFixture
{
    protected virtual string Image { get; }   // default postgres:17
    protected abstract void UseProvider(DurableTasksOptions options, string connectionString);
}

public abstract class SqlServerDurableTasksFixture : DurableTasksFixture
{
    protected virtual string Image { get; }   // default mcr.microsoft.com/mssql/server:2022-latest
    protected abstract void UseProvider(DurableTasksOptions options, string connectionString);
}
```

The McpTasks fixture's owner resolver fails on purpose for two subjects the suite reserves,
`conformance-resolver-protocol-error` and `conformance-resolver-failure` (PRO-015).

## Test classes

Each takes the fixture as its constructor argument and is an `IClassFixture<TFixture>`, so each
derived class has its own fixture (and container). Their common base `ConformanceTests<TFixture>`
resets the fixture before each test and stops the test's instances after it; derive from the three
classes below, not from it.

| Base class | `TFixture` is a | Covers |
|---|---|---|
| `TaskStoreConformanceTests<TFixture>` | `McpTaskStoreFixture` | CNF-002, any store |
| `CrossInstanceConformanceTests<TFixture>` | `McpTaskStoreFixture` | CNF-003, any store; skipped without a second instance |
| `DurableTasksConformanceTests<TFixture>` | `DurableTasksFixture` | the McpTasks-only parts of CNF-002 and CNF-003 |

Tests carry `[Trait("Req", "<ID>")]`, so `--filter-trait "Req=PRO-042"` selects them in a derived class.

## What a provider test project writes

A reference to its provider package and to `McpTasks.Conformance`, then:

```csharp
public sealed class Fixture : PostgreSqlDurableTasksFixture
{
    protected override void UseProvider(DurableTasksOptions options, string connectionString) =>
        options.UsePostgreSql(connectionString);
}

public sealed class StoreTests(Fixture fixture) : TaskStoreConformanceTests<Fixture>(fixture);
public sealed class CrossInstanceTests(Fixture fixture) : CrossInstanceConformanceTests<Fixture>(fixture);
public sealed class DurableTests(Fixture fixture) : DurableTasksConformanceTests<Fixture>(fixture);
```

SQL Server is the same with `SqlServerDurableTasksFixture` and `UseSqlServer`. Docker is required.
To run another server version, override `Image`; SQL Server 2019 is the oldest the provider supports
(SQL-001).

## Container fixtures (CNF-004)

| | PostgreSQL | SQL Server |
|---|---|---|
| Schema | `migrate` with the container's administrator | `migrate` with the container's administrator, into a database the fixture creates (not `master`) and nothing else uses yet (SQL-011) |
| Instances log in as | `mcptasks_app`, which the fixture gives a login and password (PG-004) | `mcptasks_service`, a login and user the fixture creates: member of the role `mcptasks_app` (SQL-016), with `VIEW SERVER STATE` (SQL-010) |
| Connection string | `Host`, `Port`, `Database`, `Username`, `Password` | `Server`, `Database`, `User Id`, `Password`, `TrustServerCertificate=True` (the container's certificate is self-signed) |
| Crash | each instance connects through its own in-process TCP forwarder, which is closed | same |
| Reset | empties the four tables (STO-001) | same |

## External database mode (SQL Server, CNF-011 to CNF-013)

Set `MCPTASKS_SQLSERVER_CONNECTION` to an ADO.NET connection string with administrator rights to one
existing, empty database (SQL Server or Azure SQL Database; `Encrypt=True` works). The SQL Server
fixture then starts no container and never creates or drops a database. When a test class starts it
resets that database (the `mcptasks` schema and its objects, the role `mcptasks_app`, the application
user), applies the schema with `migrate`, and creates the application user. Unset or empty: container
mode, as above. The PostgreSQL fixture has no such mode.

| | Container | External, Azure SQL Database | External, other SQL Server |
|---|---|---|---|
| Application user | login `mcptasks_service`, shared | one contained user per instance, `mcptasks_service_<instance>`, with a password, `VIEW DATABASE STATE`, created when the instance is configured | one login and user per instance, `mcptasks_service_<instance>`, `VIEW SERVER STATE` |
| Instances connect as | `mcptasks_service` | `mcptasks_service_<instance>@<server>` | `mcptasks_service_<instance>` |
| Forwarder address | `127.0.0.1` | own loopback address per instance, `127.0.0.2`, `127.0.0.3`, ... | same |
| Crash | forwarder closed | forwarder closed, the instance's user dropped (new logins fail even if rerouted), its sessions killed | same |

SqlClient caches DNS by host name only, so instances that differ only by port could be rerouted to each
other's forwarder after a cut; hence the own address and the own user. If the own address cannot be bound,
127.0.0.1 is used and a fixture note says so. Instances reach the server through their forwarders by
address and name the real host in `HostNameInCertificate`. The fixture notes list host and user per instance.
Fixtures of one process wait for each other in this mode, so test classes run one at a time whatever
the xUnit parallelism.

## Timers (CNF-007)

`DurableTasksFixture` sets these, for the instances and for `migrate`. `TaskTtl` and
`MaxConcurrentTasks` come from the `ConformanceInstance` and are set after `ConfigureOptions`; so is
a `PreStopEndpoint` of its own for each instance (HST-037). Options not listed keep their defaults.

| Option | Value |
|---|---|
| `HeartbeatIntervalSeconds` / `LeaseSeconds` / `SelfFenceAfterSeconds` | 1 / 10 / 7 (valid under HST-011) |
| `InstanceLoopInterval` / `IdleClaimInterval` | 100 ms / 200 ms |
| `ReaperInterval` / `ReaperReconnectGrace` / `ReaperHeartbeatWindow` | 500 ms / 2 s / 3 s |
| `AdmissionStatisticsInterval` / `StatusMessageInterval` | 500 ms |
| `AdmissionMinClaims` | `int.MaxValue`: the estimated wait stays unknown (PRO-004), so no call is refused as `queue_wait` |
| `GetRateLimitPerSecond` / `GetRateLimitBurst` | 1000 / 1000, so that tests may poll |
| `MainPoolMax` | 20 |
| `TerminationGracePeriodSeconds` / `DrainSafetyMargin` | 2 / 2 s, so that stopping a host does not wait (HST-016) |

It also adds one allowed origin, `https://allowed.conformance.test`, for the `Origin` tests (PRO-060).
`ConfigureOptions` must not clear `AllowedOrigins` or allow `https://unknown.conformance.test`.

The suite stops a host with a limit of 5 s, which an instance cut off from the database uses up
(CTL-044).
