-- McpTasks schema, version 1 (PG-009, STO-001...007). Idempotent: safe to run again.
-- Never edit after release; add V0002__<name>.sql instead.
-- Run by the migrate command as a role that owns the schema and may create and alter roles,
-- all scripts in version order and in one transaction. Every apply runs every script, so a later
-- script keeps what an earlier one needs to run again, keeps the previous version's statements
-- working (STO-007), and sets mcptasks.schema_version() to its own number.

CREATE SCHEMA IF NOT EXISTS mcptasks;

-- Tables (STO-001). instance_id of active_tasks has no foreign key, and finished_tasks has no
-- foreign keys, triggers or CHECK constraints (STO-002).

CREATE TABLE IF NOT EXISTS mcptasks.instances (
    instance_id      uuid        NOT NULL CONSTRAINT pk_instances PRIMARY KEY,
    state            text        NOT NULL,
    dead_reason      text        NULL,
    lease_expires_at timestamptz NOT NULL,
    claims_15m       integer     NOT NULL DEFAULT 0,
    labels           text        NULL
);

CREATE TABLE IF NOT EXISTS mcptasks.active_tasks (
    task_id        uuid        NOT NULL CONSTRAINT pk_active_tasks PRIMARY KEY,
    owner_issuer   text        NOT NULL,
    owner_subject  text        NOT NULL,
    status         text        NOT NULL,
    instance_id    uuid        NULL,
    tool_name      text        NOT NULL,
    tool_version   text        NOT NULL,
    request        bytea       NOT NULL,
    status_message text        NULL,
    queued_at      timestamptz NOT NULL,
    claimed_at     timestamptz NULL,
    created_at     timestamptz NOT NULL,
    expires_at     timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS mcptasks.input_requests (
    request_id   uuid        NOT NULL CONSTRAINT pk_input_requests PRIMARY KEY,
    task_id      uuid        NOT NULL CONSTRAINT fk_input_requests_task
                             REFERENCES mcptasks.active_tasks (task_id) ON DELETE CASCADE,
    request      bytea       NOT NULL,
    answer       bytea       NULL,
    answered_at  timestamptz NULL,
    delivered_at timestamptz NULL
);

CREATE TABLE IF NOT EXISTS mcptasks.finished_tasks (
    task_id           uuid        NOT NULL CONSTRAINT pk_finished_tasks PRIMARY KEY,
    owner_issuer      text        NOT NULL,
    owner_subject     text        NOT NULL,
    instance_id       uuid        NULL,
    tool_name         text        NOT NULL,
    status            text        NOT NULL,
    terminal_reason   text        NULL,
    status_message    text        NULL,
    created_at        timestamptz NOT NULL,
    queued_ms         bigint      NOT NULL,
    run_ms            bigint      NULL,
    ended_at          timestamptz NOT NULL,
    result            bytea       NULL,
    result_expires_at timestamptz NOT NULL,
    delete_after      timestamptz NOT NULL
);

-- Indexes (STO-003, §5.4). status_message is never indexed, so its updates can be HOT (STO-017).

CREATE INDEX IF NOT EXISTS ix_active_queue
    ON mcptasks.active_tasks (queued_at) WHERE status = 'queued';
CREATE INDEX IF NOT EXISTS ix_active_owner_q
    ON mcptasks.active_tasks (owner_issuer, owner_subject) WHERE status = 'queued';
CREATE INDEX IF NOT EXISTS ix_active_instance
    ON mcptasks.active_tasks (instance_id) WHERE instance_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_active_expires
    ON mcptasks.active_tasks (expires_at);
CREATE INDEX IF NOT EXISTS ix_input_pending
    ON mcptasks.input_requests (task_id) WHERE answered_at IS NOT NULL AND delivered_at IS NULL;
CREATE INDEX IF NOT EXISTS ix_input_task
    ON mcptasks.input_requests (task_id);
CREATE INDEX IF NOT EXISTS ix_finished_delete
    ON mcptasks.finished_tasks (delete_after);

-- Table tuning for queue churn (PG-003, §5.5).

ALTER TABLE mcptasks.active_tasks SET (
    fillfactor = 70,
    autovacuum_vacuum_scale_factor = 0,
    autovacuum_vacuum_threshold = 1000,
    autovacuum_analyze_scale_factor = 0,
    autovacuum_analyze_threshold = 1000,
    autovacuum_vacuum_cost_delay = 0);

ALTER TABLE mcptasks.input_requests SET (
    autovacuum_vacuum_scale_factor = 0,
    autovacuum_vacuum_threshold = 500);

-- Application role. The application must log in as this role: PostgreSQL applies role settings
-- to the login role only, not to its members. Created without login; the operator enables it:
--   ALTER ROLE mcptasks_app LOGIN PASSWORD '...';

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'mcptasks_app') THEN
        CREATE ROLE mcptasks_app NOLOGIN;
    END IF;
EXCEPTION
    -- Roles are cluster-wide: a migration of another database may create it at the same time.
    WHEN duplicate_object OR unique_violation THEN NULL;
END
$$;

-- COMMENT locks the role until the transaction ends, across the whole cluster, so applies to
-- several databases take turns at the role settings instead of failing on them
-- ("tuple concurrently updated"). It comes before the first ALTER ROLE for that reason.
COMMENT ON ROLE mcptasks_app IS 'McpTasks application role';

ALTER ROLE mcptasks_app SET idle_in_transaction_session_timeout = '10s'; -- PG-004
-- Data-plane timeout (PG-005). A role setting also holds behind PgBouncer in transaction mode.
-- This is the default; the migrate command then sets the configured DataStatementTimeout.
-- Control connections override it with a startup option.
ALTER ROLE mcptasks_app SET statement_timeout = '5s';

GRANT USAGE ON SCHEMA mcptasks TO mcptasks_app;
GRANT SELECT, INSERT, UPDATE, DELETE
    ON mcptasks.instances, mcptasks.active_tasks, mcptasks.input_requests, mcptasks.finished_tasks
    TO mcptasks_app;

-- Diagnostics (PG-008). A role sees the transaction start of other roles' sessions only if it may
-- read all statistics. This function gives the application the oldest age and nothing else: it
-- runs as its owner, which covers the cluster when the owner is a superuser or a member of
-- pg_read_all_stats. Autovacuum does not hold vacuum back, so it is left out.

CREATE OR REPLACE FUNCTION mcptasks.oldest_xact_age_seconds() RETURNS double precision
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, pg_temp
    AS $$
        SELECT extract(epoch FROM clock_timestamp() - min(open.started))::double precision
        FROM (SELECT xact_start AS started
              FROM pg_catalog.pg_stat_activity
              WHERE pid <> pg_backend_pid() AND backend_type IS DISTINCT FROM 'autovacuum worker'
              UNION ALL
              SELECT prepared FROM pg_catalog.pg_prepared_xacts) AS open
    $$;

REVOKE ALL ON FUNCTION mcptasks.oldest_xact_age_seconds() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION mcptasks.oldest_xact_age_seconds() TO mcptasks_app;

-- Schema version (STO-006). A function, because the schema holds exactly four tables (STO-001).

CREATE OR REPLACE FUNCTION mcptasks.schema_version() RETURNS integer
    LANGUAGE sql IMMUTABLE
    AS 'SELECT 1';

GRANT EXECUTE ON FUNCTION mcptasks.schema_version() TO mcptasks_app;
