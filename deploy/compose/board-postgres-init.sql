-- Run by the board-init service as the schema owner on every "up" of the board, after migrate.
-- Safe to repeat. Creates the read-only login of the runtime board (REF-014): it may read the
-- columns the board shows and nothing else. The columns request and result, the payloads, are
-- not granted, and every session of the role is read-only.
\set ON_ERROR_STOP on
\getenv board_password MCPTASKS_BOARD_PASSWORD

SELECT format('CREATE ROLE mcptasks_board LOGIN PASSWORD %L', :'board_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'mcptasks_board')
\gexec

ALTER ROLE mcptasks_board LOGIN PASSWORD :'board_password';
ALTER ROLE mcptasks_board SET default_transaction_read_only = on;
ALTER ROLE mcptasks_board SET statement_timeout = '5s';

GRANT USAGE ON SCHEMA mcptasks TO mcptasks_board;

GRANT SELECT (instance_id, state, dead_reason, lease_expires_at, claims_15m, labels)
    ON mcptasks.instances TO mcptasks_board;
GRANT SELECT (task_id, owner_issuer, owner_subject, status, instance_id, tool_name, status_message,
              queued_at, claimed_at, created_at, expires_at)
    ON mcptasks.active_tasks TO mcptasks_board;
GRANT SELECT (task_id, answered_at)
    ON mcptasks.input_requests TO mcptasks_board;
GRANT SELECT (task_id, owner_issuer, owner_subject, instance_id, tool_name, status, terminal_reason,
              status_message, created_at, queued_ms, run_ms, ended_at)
    ON mcptasks.finished_tasks TO mcptasks_board;
