-- The read-only login of the runtime board on SQL Server and Azure SQL Database (REF-035).
-- Run once after the schema is migrated, connected to the task database (not master), as a login
-- that may create users: the schema owner (db_owner) on Azure SQL Database, sa on the local Compose
-- container (there it must also create a server login). Safe to repeat: it also resets the password.
--
--   sqlcmd -S <server> -d <database> -U <admin> -b -v BOARD_PASSWORD="<password>" -i board-readonly-login.sql
--   (or set the environment variable BOARD_PASSWORD, which sqlcmd also expands)
--
-- BOARD_PASSWORD is a sqlcmd variable, never a literal in this file. It must not contain a single
-- quote. The user is named mcptasks_board.
--   Azure SQL Database: a contained database user WITH PASSWORD (no server login).
--   SQL Server (Compose): a server login plus a database user for it.
-- The user may SELECT exactly the columns below and nothing else: not request, not answer, not
-- result, not tool_version, no write, no EXECUTE. These are the columns the board reads
-- (samples/McpTasks.RuntimeBoard/README.md, "Tables and columns read").

SET NOCOUNT ON;

IF SERVERPROPERTY('EngineEdition') = 5   -- Azure SQL Database
BEGIN
    IF DATABASE_PRINCIPAL_ID(N'mcptasks_board') IS NULL
        CREATE USER mcptasks_board WITH PASSWORD = N'$(BOARD_PASSWORD)';
    ELSE
        ALTER USER mcptasks_board WITH PASSWORD = N'$(BOARD_PASSWORD)';
END
ELSE
BEGIN
    -- Dynamic SQL: Azure SQL Database compiles the whole batch and would reject login syntax
    -- (DEFAULT_DATABASE, CHECK_POLICY, FOR LOGIN) in this branch although it never runs there.
    IF SUSER_ID(N'mcptasks_board') IS NULL
        EXEC(N'CREATE LOGIN mcptasks_board WITH PASSWORD = N''$(BOARD_PASSWORD)'', DEFAULT_DATABASE = mcptasks, CHECK_POLICY = OFF;');
    ELSE
        EXEC(N'ALTER LOGIN mcptasks_board WITH PASSWORD = N''$(BOARD_PASSWORD)'';');

    IF DATABASE_PRINCIPAL_ID(N'mcptasks_board') IS NULL
        EXEC(N'CREATE USER mcptasks_board FOR LOGIN mcptasks_board;');
END;

GRANT SELECT (instance_id, state, dead_reason, lease_expires_at, claims_15m, labels)
    ON mcptasks.instances TO mcptasks_board;
GRANT SELECT (task_id, owner_issuer, owner_subject, status, instance_id, tool_name, status_message,
              queued_at, claimed_at, expires_at)
    ON mcptasks.active_tasks TO mcptasks_board;
GRANT SELECT (task_id, answered_at)
    ON mcptasks.input_requests TO mcptasks_board;
GRANT SELECT (task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
              status_message, queued_ms, run_ms, ended_at)
    ON mcptasks.finished_tasks TO mcptasks_board;

-- Belt and braces: no write on the schema, whatever a later grant says.
DENY INSERT, UPDATE, DELETE ON SCHEMA::mcptasks TO mcptasks_board;
