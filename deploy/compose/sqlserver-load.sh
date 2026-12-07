#!/bin/sh
# A competing CPU workload inside the db-sqlserver container (LT-L2), in the place of pgbench:
#   sh /compose/sqlserver-load.sh <clients> <seconds>
# Returns when every client has finished. The clients connect as sa with the host name
# mcptasks-load, read system views only and write nothing.

clients=${1:?usage: sqlserver-load.sh <clients> <seconds>}
seconds=${2:?usage: sqlserver-load.sh <clients> <seconds>}

# One query per client at a time, on one core each, a fraction of a second long.
query="SET NOCOUNT ON;
DECLARE @until datetime2 = DATEADD(second, $seconds, SYSUTCDATETIME()), @sink bigint;
WHILE SYSUTCDATETIME() < @until
    WITH n AS (SELECT TOP (1000) object_id AS v FROM sys.all_objects)
    SELECT @sink = SUM(CAST(CHECKSUM(a.v, b.v) AS bigint)) FROM n AS a CROSS JOIN n AS b
    OPTION (MAXDOP 1);"

pids=""
i=0
while [ "$i" -lt "$clients" ]; do
    /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -H mcptasks-load -b -Q "$query" > /dev/null &
    pids="$pids $!"
    i=$((i + 1))
done

failed=0
for pid in $pids; do
    wait "$pid" || failed=$((failed + 1))
done
echo "load: $clients clients ended, $failed with an error"
[ "$failed" = 0 ]
