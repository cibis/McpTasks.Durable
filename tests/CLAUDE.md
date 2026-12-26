# Tests (`tests`, `system-tests`) — black-box

Test sessions cannot read implementation under `src/` or `samples/`; they see specs, docs,
`Contracts/` folders, `PublicAPI.*.txt` and project files. Work through the `spec-to-tests` skill.

| Project | Module | Covers | Read |
|---|---|---|---|
| `McpTasks.Durable.Tests/` | tests | Unit tests per core module (folders `Hosting/`, `Protocol/`, `Storage/`, `Execution/`, `ControlPlane/`, `Telemetry/`) | `docs/specs/<module>.md` + that module's `Contracts/README.md` |
| `McpTasks.Durable.PostgreSql.Tests/` | tests | Conformance suite on PostgreSQL + PG-* rows | `docs/specs/postgresql.md`, `docs/specs/conformance.md` |
| `McpTasks.Durable.SqlServer.Tests/` | tests | Conformance suite on SQL Server + SQL-* rows | `docs/specs/sqlserver.md`, `docs/specs/conformance.md` |
| `McpTasks.Durable.AzureServiceBus.Tests/` | servicebus | The Service Bus signal broker (SBR-*, HST-045). Azure only: every class carries `Category=Azure`, and every test is skipped without `MCPTASKS_SERVICEBUS_NAMESPACE` | `docs/specs/servicebus.md` |
| `McpTasks.Sample.Server.Tests/` | tests | Unit tests of the sample server's database wait (`DatabaseWait.RunAsync`, REF-043 to REF-045) with a fake `TimeProvider` and a capturing logger; no Docker; part of the fast subset | `docs/specs/reference.md` rows REF-043 to REF-045 |
| `McpTasks.SystemTests/` | system-tests | Chaos CH-01…16, load LT-L1…L8 | `McpTasks.SystemTests/CLAUDE.md` |
| `McpTasks.AuthenticatedSample.Tests/` | system-tests | The authenticated sample server (`samples/McpTasks.Sample.Authenticated`): rejection cases and owner isolation with real signed tokens from a local issuer; black-box over HTTP; the same tests also run in broker mode (in-memory broker locally, real Service Bus on Azure) | `docs/specs/reference.md` (authentication rows), the sample's README |

Unit tests and provider tests may use internal contracts (the core grants `InternalsVisibleTo` to
the unit test project, both provider test projects and the Service Bus test project), but only the types in `Contracts/` folders
— never other internal types. Provider tests (`Provider/`) drive the Storage contracts. Fakes of
contracts live in `McpTasks.Durable.Tests/Fakes/`.

Provider-neutral test bodies live in the PostgreSQL test project and are linked into the SQL Server
project (`SQLSERVER_TESTS` selects the provider), so both run the same assertions. Per-provider SQL
goes in each project's `Database/` helpers.

## SQL Server provider tests against one external database

`McpTasks.Durable.SqlServer.Tests` (outside `Conformance/`) runs in two modes:

- **Container mode** (default, variable unset): one SQL Server container for the project, a new database per test.
- **External mode**: `MCPTASKS_SQLSERVER_CONNECTION` set and non-empty to an ADO.NET connection string with
  admin rights to ONE existing, empty database (SQL Server or Azure SQL Database). No container is started
  and no database is ever created, altered or dropped. Every `CreateDatabaseAsync` / `CreateEmptyDatabaseAsync`
  resets that database instead (database triggers, foreign keys, every object and user schema, the users and
  the role `mcptasks_app`), applies the schema with `migrate` and creates the users. On Azure SQL Database
  the application users are contained users with a password (`mcptasks_service@<server>` as login name,
  `VIEW DATABASE STATE`); elsewhere they are logins as in container mode. Test classes wait for each other
  (`ExternalClassGate`, a class fixture of `IServerTests`, one process-wide semaphore), so classes never
  run in parallel against the database. The shipped conformance fixture has its own semaphore: do not run
  the `Conformance` classes and the provider classes in the same process in this mode.
- **`[Trait("Server", "Own")]`** (class or method) marks tests that need a server of their own: `sa`,
  `CREATE DATABASE`, a second database, server logins, `ALTER DATABASE ... SET` options, a container, a time
  zone, a TCP forwarder in front of the server, a default connect timeout under test (external mode forces 60 s). They are excluded in external mode with
  `--filter-not-trait "Server=Own"`. A test without the trait must pass in external mode; where only some
  methods of a class need the server, the trait is on the methods and the class stays in a group.
- **`azure-groups.json`** (copied to the output): `groups` (at most 4: a run also needs one database for the fast tier and one for the system scenarios,
  and at most 6 databases are allowed per run; each group has a `name` and `classes`) are the
  jobs of the Azure run, each in a process of its own (never together with the `Conformance` classes), `ownServer` the classes whose tests are all Own. Every test class outside
  `Conformance/` with a test that is not Own is in exactly one group; `AzureGroupsTests` fails when the file
  and the classes disagree (it needs no database). The durations in it are estimates.
  The CI scripts in `eng/azure/` read it (`docs/specs/cloud.md`).

Run a group locally against a container (`dotnet build` first; substitute the group's classes):

```bash
docker run -d --name mcptasks-ext -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=Ext-passw0rd!" -p 127.0.0.1::1433 mcr.microsoft.com/mssql/server:2022-latest
docker port mcptasks-ext 1433            # the host port; then create the empty database once: CREATE DATABASE ext_empty
export MCPTASKS_SQLSERVER_CONNECTION="Server=127.0.0.1,<port>;Database=ext_empty;User Id=sa;Password=Ext-passw0rd!;TrustServerCertificate=True;Encrypt=True"
dotnet test --project tests/McpTasks.Durable.SqlServer.Tests --no-build --filter-not-trait "Server=Own" \
  --filter-class "*.SchemaTests" --filter-class "*.CollationTests"      # the classes of one group
docker rm -f mcptasks-ext
```

## SQL Server tests in broker mode with the real Service Bus (Azure parity)

`McpTasks.Durable.SqlServer.Tests` only (`Database/ServiceBusQueuePairs.cs`). Unset: nothing changes, every
host runs in polling mode (or with the in-memory broker where a test registers it).

- **`MCPTASKS_SERVICEBUS_NAMESPACE`** set and non-empty (fully qualified, e.g. `<name>.servicebus.windows.net`):
  every fixture or test that starts server instances registers `AddMcpTasksAzureServiceBus(namespace,
  <one shared credential>, ...)`: one process-wide `CachedAzureCliCredential` (the `az login` identity, `Database/CachedAzureCliCredential.cs`; a token is kept until 5 minutes before it expires and concurrent callers share one fetch), so it runs in broker mode: the conformance
  fixture `SqlServerFixture` through its CNF-014 `ConfigureServices` hook, and the provider classes
  `BrokerModeTests` (trait `Broker=Real`), `HostingStartupTests` and `GuardrailTests`.
- **`MCPTASKS_SERVICEBUS_QUEUE_PAIRS`**: comma-separated positive numbers; `n` is the pair `work-n` /
  `signals-n` (`WorkQueueName` / `SignalQueueName` of `AzureServiceBusBrokerOptions`). The runner gives each
  test process a set disjoint from every other process running at the same time. Unset or empty: the one pair
  `work` / `signals`. The queues must exist (Bicep, SBR-008); nothing is created at run time.
- **One pair per deployment.** A deployment (the instances that share a database at one time) holds one pair;
  two never hold the same pair at once. Holders: each conformance fixture (one per conformance class
  `StoreTests`, `CrossInstanceTests`, `DurableTests`, from its start to its end, taken after the fixture's own
  initialization); each `BrokerModeTests` test (its two hosts); `HostingStartupTests` and `GuardrailTests` for
  the whole class (taken at the first host, inside a test, so after `ExternalClassGate`). With no free pair a
  holder waits, so a smaller set serializes them. A returned pair is drained first (work queue, `leader`
  session, the instance sessions it knows; about 7 s).
- **Pairs per process:** 1 always suffices. In external mode (Azure SQL) classes run one at a time, so a
  provider group process (g1…g4) uses 1 at most; a conformance process uses 1 at most if the fixture's own
  external-mode wait is in its initialization, otherwise up to 3 (the extra ones only wait). In container mode
  (classes in parallel) up to 3 for the conformance classes plus 3 for the three provider classes; fewer only
  waits.
- Never point it at the sample server's namespace, and never give two processes running at once the same number.

## Authenticated sample tests in broker mode

`McpTasks.AuthenticatedSample.Tests` runs the local-issuer tests (not `Realm=Keycloak`) in polling mode
(the sample as a child process) and in broker mode (two instances of the sample hosted in the test process with
`WebApplicationFactory<Program>`, one shared broker, `ServiceBus:Namespace` unset so the sample registers none).
Broker mode uses the in-memory broker (the core test fake `InMemorySignalBroker`, linked as source) unless
`MCPTASKS_SERVICEBUS_NAMESPACE` is set and non-empty; then it registers the real Service Bus broker through the
sample's `ServiceBus:Namespace`, `ServiceBus:WorkQueueName` and `ServiceBus:SignalQueueName` on one queue pair from
`MCPTASKS_SERVICEBUS_QUEUE_PAIRS` (same pair rules and exclusive lease as the SQL Server project; the lease code
is linked from `McpTasks.Durable.SqlServer.Tests/Database/`), the sample's own `DefaultAzureCredential` (the
`az login` identity; `CachedAzureCliCredential` only drains the pair), and the external Azure SQL database
`MCPTASKS_SQLSERVER_CONNECTION` (reset and migrated by the fixture exactly as in the SQL Server project's external
mode; unset: the PostgreSQL container). The Keycloak tests (manual workflow) run in broker mode with the in-memory
broker only and never on Azure.

On Azure only the tests with the trait `Broker=Real` run (the project then starts no Docker container and no child process):
filter `--filter-trait "Broker=Real"`, with all three variables set. The identity needs Service Bus data roles on the namespace.

## Commands

```bash
powershell -File eng/test-fast.ps1                  # default subset (see the root CLAUDE.md)
dotnet test --project <test project> --filter-trait "Req=EXE-021"   # one requirement
dotnet test --filter-not-trait "Category=System"    # full run: needs the user's approval
dotnet test --project tests/McpTasks.AuthenticatedSample.Tests   # authenticated sample, real tokens: the whole project is in the full run; the fast subset runs it without Realm=Keycloak and Slow=true (needs Docker)
```
