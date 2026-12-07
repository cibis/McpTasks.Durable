#!/bin/sh
# Compose has no preStop hook that every version supports. This wrapper provides one: on stop it
# runs "mcp-server prestop" while the server is still serving, then sends the server SIGTERM.
# "docker compose kill" sends SIGKILL and skips all of it, as a crash does.

/app/mcp-server &
server=$!
stopping=0

stop() {
    stopping=1
    echo "prestop: starting"
    /app/mcp-server prestop
    echo "prestop: exit code $?, sending SIGTERM to the server"
    kill -TERM "$server"
}
trap stop TERM

wait "$server"
status=$?
if [ "$stopping" = 1 ]; then
    # The signal interrupted the first wait; this one returns the server's exit code.
    wait "$server"
    status=$?
    echo "prestop: server exited with code $status"
fi
exit "$status"
