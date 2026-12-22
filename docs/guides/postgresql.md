# Deploying on PostgreSQL

What a deployment has to do. The requirements are in `docs/specs/postgresql.md` (PG) and
`docs/specs/hosting.md` (HST); the `postgres` profile of `deploy/compose` is a working example.

## Two logins

| Login | Used by | Needs |
|---|---|---|
| Schema owner | `/app/mcp-server migrate` | Create the schema; create and alter the role `mcptasks_app`. Superuser, or member of `pg_read_all_stats` (`GRANT pg_read_all_stats TO <owner>`), so that `mcptasks.db.oldest_xact_age` covers other roles' sessions. |
| `mcptasks_app` | the servers | Nothing else: `migrate` grants it the schema. |

If the role does not exist, `migrate` creates `mcptasks_app` without login. Either of these gives the
servers a login:

- Create the role beforehand with a login and a password, for example in the database init script.
  `migrate` accepts the existing role, configures it and grants it the schema. A Compose-friendly
  init script (`deploy/compose/postgres-init.sql` does this):

  ```sql
  \getenv app_password MCPTASKS_APP_PASSWORD
  CREATE ROLE mcptasks_app LOGIN PASSWORD :'app_password';
  ```

- Or run `ALTER ROLE mcptasks_app LOGIN PASSWORD '…';` between `migrate` and the start of the servers.

The servers must log in as this role itself: its settings do not pass to members.

## Migrate before the servers

Run `migrate` as a job that finishes before the servers start (and before each upgrade), from the
same image. A server with a missing or older schema does not start. A rolling deploy may move at
most one schema version.

Give the job the same `Tasks__DataStatementTimeout` as the servers: on PostgreSQL the value takes
effect only when the schema is applied, on sessions opened afterwards.

## Connections

Each server uses up to `Tasks__MainPoolMax` (20) + 3 connections:

```
instances × (MainPoolMax + 3) + reserve ≤ max_connections
```

The provider sets the main pool size, whatever the connection string says.

In the standard `mcr.microsoft.com/dotnet/aspnet` image, Npgsql prints `Error: libgssapi_krb5.so.2:
cannot open shared object file` at start. It is harmless. Add `GSS Encryption Mode=Disable` to the
connection string to remove it (the Compose files do).

Behind PgBouncer in transaction mode, pool the main connections only and give the three control
connections a direct connection string:

```csharp
o.UsePostgreSql(pooledConnectionString, directConnectionString);
```

(the sample server: `ConnectionStrings__Tasks` and `ConnectionStrings__TasksControl`). `migrate`
uses the first one. Turn Npgsql automatic preparation off, or use PgBouncer 1.21+ with
`max_prepared_statements`. This setup is not verified (load test LT-L8).

## Data Protection, server wiring, retries and logs

Provider-neutral: see [server-wiring.md](server-wiring.md) (Data Protection, server wiring and allowed
origins, retrying a tool call, refusals in the server log).

## Optional broker

Without a broker the instances poll the database (polling mode; an idle instance backs off up to
5 s). They can use Azure Service Bus instead: `signal-broker.md`. On PostgreSQL broker mode is tested
locally only, with an in-memory broker; it is not run in Azure.

## Tools that ask for input

Not specific to PostgreSQL: see [input-requests.md](input-requests.md).
