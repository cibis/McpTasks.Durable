# DD-10 · Schema is applied by a `migrate` command of the server

## Decision
The "migration bundle" of §11.1 is the server executable itself, run with the `migrate` command
(`/app/mcp-server migrate`). The command applies the provider's embedded SQL scripts in version
order and exits. The migrate job runs the same image as the apps. The startup message for a missing
or older schema names this command (HST-022).

## Why
The scripts are already embedded and versioned. An EF Core bundle would add a design-time package, a
tool, a startup project, a context and a history table only to run those same scripts.

## Consequences
Hosting provides the entry point next to `prestop`; each provider applies its scripts; the sample
server and Compose wire the command and the job. No `dotnet-ef` dependency. The job needs a login
that may create the schema, which is not the application role.

## Revisit when
A team must migrate from a pipeline that cannot run the server image.
