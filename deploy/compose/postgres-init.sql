-- Runs once, when the database volume is first initialised.
-- The server logs in as mcptasks_app. The migrate command would create the role without login; the
-- deployment enables it. Creating it here with a password does both before migrate runs, which
-- then configures it and grants it access to the schema (PG-004).
\getenv app_password MCPTASKS_APP_PASSWORD
CREATE ROLE mcptasks_app LOGIN PASSWORD :'app_password';
