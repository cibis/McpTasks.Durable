-- McpTasks schema, version 1. SQL Server 2019+, Azure SQL Database, Azure SQL Managed Instance.
-- Idempotent. Applied by the server's `migrate` command inside one transaction, after the command
-- has set READ_COMMITTED_SNAPSHOT and ACCELERATED_DATABASE_RECOVERY, which ALTER DATABASE does not
-- allow inside a transaction. One batch: no GO separators.
--
-- Ids are uniqueidentifier. Primary keys on the random ids are nonclustered; every table is
-- clustered on an ascending key, so random ids do not split the table's pages.
-- Times are datetime2 holding UTC, written from SYSUTCDATETIME().
-- Text that identifies something is compared by code point (BIN2), not by the database collation.

SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;

IF SCHEMA_ID(N'mcptasks') IS NULL
    EXEC (N'CREATE SCHEMA mcptasks');

IF OBJECT_ID(N'mcptasks.instances', N'U') IS NULL
BEGIN
    CREATE TABLE mcptasks.instances (
        seq              bigint IDENTITY(1, 1) NOT NULL,
        instance_id      uniqueidentifier NOT NULL
                         CONSTRAINT pk_instances PRIMARY KEY NONCLUSTERED,
        state            nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
        dead_reason      nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        lease_expires_at datetime2(6) NOT NULL,
        claims_15m       int NOT NULL CONSTRAINT df_instances_claims_15m DEFAULT 0,
        labels           nvarchar(max) NULL);

    CREATE UNIQUE CLUSTERED INDEX cx_instances ON mcptasks.instances (seq);
END;

-- instance_id has no foreign key (STO-002).
IF OBJECT_ID(N'mcptasks.active_tasks', N'U') IS NULL
BEGIN
    CREATE TABLE mcptasks.active_tasks (
        seq            bigint IDENTITY(1, 1) NOT NULL,
        task_id        uniqueidentifier NOT NULL
                       CONSTRAINT pk_active_tasks PRIMARY KEY NONCLUSTERED,
        owner_issuer   nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        owner_subject  nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        status         nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
        instance_id    uniqueidentifier NULL,
        tool_name      nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
        tool_version   nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
        request        varbinary(max) NOT NULL,
        status_message nvarchar(max) NULL,
        queued_at      datetime2(6) NOT NULL,
        claimed_at     datetime2(6) NULL,
        created_at     datetime2(6) NOT NULL,
        expires_at     datetime2(6) NOT NULL);

    CREATE UNIQUE CLUSTERED INDEX cx_active_tasks ON mcptasks.active_tasks (seq);

    -- Claim and queue depth. Every insert lands on its last page.
    CREATE INDEX ix_active_queue ON mcptasks.active_tasks (queued_at)
        INCLUDE (tool_name)
        WHERE status = N'queued'
        WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON);

    -- Per-owner cap.
    CREATE INDEX ix_active_owner_q ON mcptasks.active_tasks (owner_issuer, owner_subject)
        WHERE status = N'queued';

    -- Instance loop and reaper sweep.
    CREATE INDEX ix_active_instance ON mcptasks.active_tasks (instance_id)
        WHERE instance_id IS NOT NULL;

    -- TTL.
    CREATE INDEX ix_active_expires ON mcptasks.active_tasks (expires_at);
END;

IF OBJECT_ID(N'mcptasks.input_requests', N'U') IS NULL
BEGIN
    CREATE TABLE mcptasks.input_requests (
        seq          bigint IDENTITY(1, 1) NOT NULL,
        request_id   uniqueidentifier NOT NULL
                     CONSTRAINT pk_input_requests PRIMARY KEY NONCLUSTERED,
        task_id      uniqueidentifier NOT NULL
                     CONSTRAINT fk_input_requests_active_tasks
                     REFERENCES mcptasks.active_tasks (task_id) ON DELETE CASCADE,
        request      varbinary(max) NOT NULL,
        answer       varbinary(max) NULL,
        answered_at  datetime2(6) NULL,
        delivered_at datetime2(6) NULL);

    CREATE UNIQUE CLUSTERED INDEX cx_input_requests ON mcptasks.input_requests (seq);

    -- Pending answers.
    CREATE INDEX ix_input_pending ON mcptasks.input_requests (task_id)
        INCLUDE (request_id, answered_at, delivered_at)
        WHERE answered_at IS NOT NULL AND delivered_at IS NULL;

    -- Cascade delete.
    CREATE INDEX ix_input_task ON mcptasks.input_requests (task_id);
END;

-- No foreign keys, triggers or CHECK constraints: the move writes this table with OUTPUT ... INTO.
IF OBJECT_ID(N'mcptasks.finished_tasks', N'U') IS NULL
BEGIN
    CREATE TABLE mcptasks.finished_tasks (
        seq               bigint IDENTITY(1, 1) NOT NULL,
        task_id           uniqueidentifier NOT NULL
                          CONSTRAINT pk_finished_tasks PRIMARY KEY NONCLUSTERED,
        owner_issuer      nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        owner_subject     nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        instance_id       uniqueidentifier NULL,
        tool_name         nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
        status            nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
        terminal_reason   nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        status_message    nvarchar(max) NULL,
        created_at        datetime2(6) NOT NULL,
        queued_ms         bigint NOT NULL,
        run_ms            bigint NULL,
        ended_at          datetime2(6) NOT NULL,
        result            varbinary(max) NULL,
        result_expires_at datetime2(6) NOT NULL,
        delete_after      datetime2(6) NOT NULL);

    CREATE UNIQUE CLUSTERED INDEX cx_finished_tasks ON mcptasks.finished_tasks (delete_after, seq);

    -- Narrow index for counting the cleaner's backlog.
    CREATE INDEX ix_finished_delete ON mcptasks.finished_tasks (delete_after);
END;

-- The tool names a claim is given, each with a '.' appended, so that a trailing space counts.
IF TYPE_ID(N'mcptasks.tool_names') IS NULL
    CREATE TYPE mcptasks.tool_names AS TABLE (
        tool_key nvarchar(257) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY);

-- No lock escalation on the queue churn tables. Batch sizes alone do not prevent it: a statement
-- also locks the deleted rows not yet cleaned up that it reads over at the head of an index, and
-- escalation would lock the whole table, which READPAST cannot skip.
ALTER TABLE mcptasks.active_tasks SET (LOCK_ESCALATION = DISABLE);
ALTER TABLE mcptasks.input_requests SET (LOCK_ESCALATION = DISABLE);
ALTER TABLE mcptasks.finished_tasks SET (LOCK_ESCALATION = DISABLE);

-- The schema version. Every later script replaces the function with its own number.
EXEC (N'CREATE OR ALTER FUNCTION mcptasks.schema_version() RETURNS int AS BEGIN RETURN 1; END');

-- The application's rights. Add the application's database user to this role.
IF DATABASE_PRINCIPAL_ID(N'mcptasks_app') IS NULL
    CREATE ROLE mcptasks_app;

GRANT SELECT, INSERT, UPDATE, DELETE, EXECUTE ON SCHEMA::mcptasks TO mcptasks_app;
