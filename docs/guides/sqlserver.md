# Deploying on SQL Server

What a deployment has to do. The requirements are in `docs/specs/sqlserver.md` (SQL) and
`docs/specs/hosting.md` (HST); the `sqlserver` profile of `deploy/compose` is a working example
(SQL Server 2022 in a container). The provider tests, the conformance suite and the system tests are
also verified on Azure SQL Database; Azure SQL Managed Instance is not verified.

## The database

SQL Server 2019 or later, Azure SQL Database or Azure SQL Managed Instance. Create the database
before the first `migrate`.

Two options of the database matter:

| Option | Needed | If off |
|---|---|---|
| `READ_COMMITTED_SNAPSHOT` | yes | The server does not start. |
| `ACCELERATED_DATABASE_RECOVERY` | strongly advised | The server logs a warning. |

`migrate` turns on what is off, but it then needs the database to itself: while other sessions use
it, it fails after about a minute. Either run it before anything else connects, or set both options
beforehand:

```sql
ALTER DATABASE mcptasks SET READ_COMMITTED_SNAPSHOT ON;
ALTER DATABASE mcptasks SET ACCELERATED_DATABASE_RECOVERY = ON;
```

## Two logins

| Login | Used by | Needs |
|---|---|---|
| Migrate login | `/app/mcp-server migrate` | Create the schema `mcptasks` and a role, and alter the database; the Compose example makes it `db_owner`. |
| Application login | the servers | Its user in the database role `mcptasks_app`; for the gauges `VIEW SERVER STATE`. |

`migrate` creates the role `mcptasks_app` if it is missing and grants it the schema. Add the
application's user to it once, after the first `migrate`:

```sql
ALTER ROLE mcptasks_app ADD MEMBER mcptasks_server;
```

(or create the role yourself beforehand and add the user then, as `deploy/compose/sqlserver-init.sql`
does).

For `mcptasks.db.cleanup_debt` and `mcptasks.db.oldest_xact_age`:

```sql
-- SQL Server and Managed Instance, in master
GRANT VIEW SERVER STATE TO mcptasks_server;
-- Azure SQL Database, in the task database
GRANT VIEW DATABASE STATE TO mcptasks_server;
```

Without it the server runs, the two gauges are empty and a warning is logged.

## Migrate before the servers

Run `migrate` as a job that finishes before the servers start (and before each upgrade), from the
same image. A server with a missing or older schema does not start. A rolling deploy may move at
most one schema version.

## Connections

One connection string is enough:

```csharp
o.UseSqlServer(connectionString);
```

(the sample server: `Tasks__Provider=sqlserver` and `ConnectionStrings__Tasks`;
`ConnectionStrings__TasksControl` is for PostgreSQL only and is refused). The library sets the main
pool size, the command timeouts and the application names of its control connections itself: the
configured `Application Name` (without one, `McpTasks`) followed by ` (mcptasks-heartbeat)`,
` (mcptasks-instance-loop)` or ` (mcptasks-leader)`.

Each server uses up to `Tasks__MainPoolMax` (20) + 3 connections. Mind the connection or worker
limit of an Azure SQL tier (an S1 database refuses requests beyond 90 concurrent ones):

```
instances × (MainPoolMax + 3) + reserve ≤ limit
```

## Data Protection and server wiring

The same on both databases: see [server-wiring.md](server-wiring.md); protecting the keys (Azure Key Vault) is in `data-protection.md`. The key ring is needed only
when the host calls `UseDataProtection()`, as the sample does; it keeps its
key ring in the task database (`mcp_server.data_protection_keys`, created by its `migrate`, which
grants the role `mcptasks_app` `SELECT` and `INSERT` on it).

## Optional broker

On SQL Server and Azure SQL the instances can use Azure Service Bus instead of polling each other
through the database: `signal-broker.md`. It is tested in Azure with Azure SQL, and locally with an
in-memory broker.

## Tools, clients and logs

The same on both databases:

- Server wiring (health checks, preStop and shutdown, allowed origins), retrying a tool call and
  refusals in the server log: [server-wiring.md](server-wiring.md)
- Tools that ask for input, and answering input requests: [input-requests.md](input-requests.md)

## Scale to zero with Azure SQL serverless

The sample server can run on Azure Container Apps with zero replicas while idle, and the database
can pause as well. What must be true:

- The database is Azure SQL serverless with auto-pause.
- The app sets `Sample:BusyMarker:StorageAccount` (the optional busy marker, REF-046 to REF-051): it
  keeps a short-lived message in a Storage queue while tasks run, wait for input or are queued, and a
  queue scale rule keeps the replica up while that message exists. The decision uses the library's
  metrics in process and never touches the database.
- No scale rule polls the database: a rule that queries it keeps it awake.
- The app sets `Sample:DatabaseWaitSeconds` (REF-043 to REF-045), so the first start after a pause
  waits for the database to resume instead of failing.

Setup steps: `deploy/azure/SETUP.md`, section 27. In one measured run the first call from idle took
27.4 s; that is a measurement, not a promise.
