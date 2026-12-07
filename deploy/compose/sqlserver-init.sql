-- Run by the init-sqlserver service as sa on every "up", before migrate. Safe to repeat.
-- $(MCPTASKS_OWNER_PASSWORD) and $(MCPTASKS_APP_PASSWORD) come from the environment of sqlcmd.
-- Passwords of logins that exist are not changed.

IF DB_ID(N'mcptasks') IS NULL
    CREATE DATABASE mcptasks;
GO

-- Both options are set while nothing else uses the database. migrate would turn them on itself
-- (SQL-011). NO_WAIT: fail rather than wait for, or end, the sessions of a running server.
IF EXISTS (SELECT 1 FROM sys.databases WHERE name = N'mcptasks' AND is_read_committed_snapshot_on = 0)
    ALTER DATABASE mcptasks SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT;
GO

IF EXISTS (SELECT 1 FROM sys.databases WHERE name = N'mcptasks' AND is_accelerated_database_recovery_on = 0)
    ALTER DATABASE mcptasks SET ACCELERATED_DATABASE_RECOVERY = ON WITH NO_WAIT;
GO

-- The login of migrate.
IF SUSER_ID(N'mcptasks_owner') IS NULL
    CREATE LOGIN mcptasks_owner WITH PASSWORD = N'$(MCPTASKS_OWNER_PASSWORD)', DEFAULT_DATABASE = mcptasks;
GO

-- The login of the servers.
IF SUSER_ID(N'mcptasks_server') IS NULL
    CREATE LOGIN mcptasks_server WITH PASSWORD = N'$(MCPTASKS_APP_PASSWORD)', DEFAULT_DATABASE = mcptasks;
GO

-- For the gauges db.cleanup_debt and db.oldest_xact_age (SQL-010). Granted in master.
GRANT VIEW SERVER STATE TO mcptasks_server;
GO

USE mcptasks;
GO

IF DATABASE_PRINCIPAL_ID(N'mcptasks_owner') IS NULL
    CREATE USER mcptasks_owner FOR LOGIN mcptasks_owner;
ALTER ROLE db_owner ADD MEMBER mcptasks_owner;
GO

-- migrate creates this role if it is missing (SQL-016) and grants it the schema. Creating it here
-- lets the server user join it before the first migrate, so no step is needed afterwards.
IF DATABASE_PRINCIPAL_ID(N'mcptasks_app') IS NULL
    CREATE ROLE mcptasks_app;
IF DATABASE_PRINCIPAL_ID(N'mcptasks_server') IS NULL
    CREATE USER mcptasks_server FOR LOGIN mcptasks_server;
ALTER ROLE mcptasks_app ADD MEMBER mcptasks_server;
GO
