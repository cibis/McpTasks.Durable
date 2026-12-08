using System.Data.Common;
using System.Globalization;
using McpTasks.Durable.Hosting.Contracts;
using McpTasks.Durable.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace McpTasks.Durable.PostgreSql.Tests.Provider;

/// <summary>The PostgreSQL part: the administrator's connection and everything said in PostgreSQL's SQL.</summary>
internal sealed partial class ProviderDatabase
{
    /// <summary>Nothing listens on port 1.</summary>
    public const string Unreachable =
        "Host=127.0.0.1;Port=1;Username=nobody;Password=nothing;Database=none;Timeout=2";

    /// <summary>Command timeout 3 s plus twice the connect timeout of 5 s (PG-013).</summary>
    public static readonly TimeSpan SilentControlStatementBound = TimeSpan.FromSeconds(13);

    private ProviderDatabase(ServiceProvider services, TestDatabase database, NpgsqlConnection admin)
    {
        _services = services;
        Database = database;
        Admin = admin;
    }

    public NpgsqlConnection Admin { get; }

    public static async Task<ProviderDatabase> CreateAsync(PostgreSqlServer server)
    {
        var database = await server.CreateDatabaseAsync();
        var admin = await Probe.OpenAsync(database.Admin);
        return new ProviderDatabase(Services(database.App), database, admin);
    }

    public static void Select(
        DurableTasksOptions options, string connectionString, string? controlConnectionString = null)
    {
        if (controlConnectionString is null)
        {
            options.UsePostgreSql(connectionString);
        }
        else
        {
            options.UsePostgreSql(connectionString, controlConnectionString);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Admin.DisposeAsync();
        await _services.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
    }

    /// <summary>A forwarder to the database, and the connection string that goes through it.</summary>
    public static SilencingForwarder Forwarder(string connectionString, out string through)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        var forwarder = new SilencingForwarder(settings.Host!, settings.Port);
        settings.Host = "127.0.0.1";
        settings.Port = forwarder.Port;
        // No TLS or GSS negotiation, so that every byte through the forwarder is the protocol's.
        settings.SslMode = SslMode.Disable;
        settings.GssEncryptionMode = GssEncryptionMode.Disable;
        through = settings.ConnectionString;
        return forwarder;
    }

    /// <summary>An instance whose control connections go through this connection string.</summary>
    public RunningControlPlane PlaneWithControlThrough(string through, Action<DurableTasksOptions> configure) =>
        new(Database.App, configure, through);

    public static Task<int> SetSchemaVersionAsync(NpgsqlConnection admin, int version) =>
        admin.ExecuteAsync(
            "CREATE OR REPLACE FUNCTION mcptasks.schema_version() RETURNS integer " +
            $"LANGUAGE sql STABLE AS 'SELECT {version}'");

    /// <summary>The control statement was ended by the server's limit (PG-013).</summary>
    public static void AssertServerLimit(DbException failure) =>
        Assert.Equal(PostgresErrorCodes.QueryCanceled, Assert.IsType<PostgresException>(failure).SqlState);

    /// <summary>Sets a time column to this many seconds from the database's now.</summary>
    public Task<int> SetTimeAsync(string table, string column, int secondsFromNow, string? where = null) =>
        Admin.ExecuteAsync(
            $"UPDATE mcptasks.{table} SET {column} = now() + make_interval(secs => {secondsFromNow})" +
            Where(where));

    /// <summary>The time minus the database's now, in seconds.</summary>
    public Task<double> SecondsFromNowAsync(string table, string column, string? where = null) =>
        Admin.ScalarAsync<double>(
            $"SELECT extract(epoch FROM ({column}) - now())::float8 FROM mcptasks.{table}" + Where(where));

    /// <summary>The second time minus the first, in seconds.</summary>
    public Task<double> SecondsBetweenAsync(string table, string from, string to, string? where = null) =>
        Admin.ScalarAsync<double>(
            $"SELECT extract(epoch FROM {to} - {from})::float8 FROM mcptasks.{table}" + Where(where));

    public Task<DateTime> NowAsync() => Admin.ScalarAsync<DateTime>("SELECT now()");

    /// <summary>Inserts finished rows whose <c>delete_after</c> is this many seconds from now.</summary>
    public async Task<int> InsertFinishedAsync(int secondsToDelete, int count = 1)
    {
        var inserted = 0;
        for (var left = count; left > 0; left -= 50_000)
        {
            inserted += await Admin.ExecuteAsync(
                "INSERT INTO mcptasks.finished_tasks (task_id, owner_issuer, owner_subject, tool_name, status, " +
                "created_at, queued_ms, ended_at, result_expires_at, delete_after) " +
                "SELECT gen_random_uuid(), 'i', 's', 't', 'completed', now(), 0, now(), now(), " +
                "now() + make_interval(secs => $1) FROM generate_series(1, $2)",
                (double)secondsToDelete,
                Math.Min(left, 50_000));
        }

        return inserted;
    }

    /// <summary>Inserts copies of an active task under new ids.</summary>
    public Task<int> CopyTaskAsync(Guid task, int copies) =>
        Admin.ExecuteAsync(
            "INSERT INTO mcptasks.active_tasks SELECT (jsonb_populate_record(t, " +
            "jsonb_build_object('task_id', gen_random_uuid()))).* " +
            "FROM mcptasks.active_tasks t, generate_series(1, $2) WHERE t.task_id = $1",
            task,
            copies);

    public Task<int> RefreshFinishedStatisticsAsync() => Admin.ExecuteAsync("VACUUM ANALYZE mcptasks.finished_tasks");

    /// <summary>A leader connection on which nothing can be written.</summary>
    public async Task<DbConnection> OpenReadOnlyLeaderAsync()
    {
        var connection = await OpenAsync(ConnectionPlane.Leader);
        await using var command = connection.CreateCommand();
        command.CommandText = "SET default_transaction_read_only = on";
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    /// <summary>A transaction of another session, to hold locks with.</summary>
    public async Task<HeldTransaction> BeginAsync()
    {
        var connection = await Probe.OpenAsync(Database.Admin);
        return new HeldTransaction(connection, await connection.BeginTransactionAsync(Token));
    }

    /// <summary>A transaction that has written and has been open for more than a second.</summary>
    public async Task<HeldTransaction> HoldOldTransactionAsync()
    {
        var held = await BeginAsync();
        await held.ExecuteAsync("SELECT txid_current()");
        await Admin.WaitUntilAsync(
            "SELECT now() - xact_start > interval '1 second' FROM pg_stat_activity WHERE pid = $1",
            held.SessionId);
        return held;
    }

    /// <summary>Every instance insert fails; the attempts are counted.</summary>
    public async Task RefuseRegistrationsAsync()
    {
        // A sequence is not rolled back with the refused registration: it counts the attempts.
        await Admin.ExecuteAsync("CREATE SEQUENCE public.attempts");
        await Admin.ExecuteAsync(
            "CREATE FUNCTION public.refuse_insert() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS " +
            "$$ BEGIN PERFORM nextval('public.attempts'); RAISE EXCEPTION 'refused'; END $$");
        await Admin.ExecuteAsync(
            "CREATE TRIGGER refuse_insert BEFORE INSERT ON mcptasks.instances " +
            "FOR EACH ROW EXECUTE FUNCTION public.refuse_insert()");
    }

    public Task<long> RegistrationAttemptsAsync() =>
        Admin.ScalarAsync<long>("SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM public.attempts");

    public Task<int> AllowRegistrationsAsync() =>
        Admin.ExecuteAsync("DROP TRIGGER refuse_insert ON mcptasks.instances");

    /// <summary>
    /// Every update of an instance row fails; with an id, only an update that leaves that row active.
    /// </summary>
    public async Task RefuseInstanceUpdatesAsync(Guid? instance = null)
    {
        await Admin.ExecuteAsync(
            "CREATE FUNCTION public.refuse() RETURNS trigger LANGUAGE plpgsql AS " +
            "$$ BEGIN RAISE EXCEPTION 'refused'; END $$");
        await Admin.ExecuteAsync(
            "CREATE TRIGGER refuse BEFORE UPDATE ON mcptasks.instances FOR EACH ROW " +
            (instance is null
                ? string.Empty
                : $"WHEN (OLD.instance_id = '{instance}' AND NEW.state = 'active') ") +
            "EXECUTE FUNCTION public.refuse()");
    }

    /// <summary>Records every update of an instance row with its time and the lease it leaves.</summary>
    public async Task RecordBeatsAsync()
    {
        await Admin.ExecuteAsync("CREATE TABLE public.beats (at timestamptz, lease interval)");
        await Admin.ExecuteAsync(
            "CREATE FUNCTION public.record() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS " +
            "$$ BEGIN INSERT INTO public.beats VALUES (clock_timestamp(), NEW.lease_expires_at - now()); " +
            "RETURN NULL; END $$");
        await Admin.ExecuteAsync(
            "CREATE TRIGGER record AFTER UPDATE ON mcptasks.instances " +
            "FOR EACH ROW EXECUTE FUNCTION public.record()");
    }

    public async Task<IReadOnlyList<(DateTime At, double LeaseSeconds)>> BeatsAsync() =>
        [.. (await Admin.RowsAsync(
                "SELECT extract(epoch FROM at), extract(epoch FROM lease) FROM public.beats ORDER BY at"))
            .Select(row => row.Split('|'))
            .Select(columns => (FromEpoch(columns[0]), Number(columns[1])))];

    /// <summary>The heartbeat statements waiting for a lock, when only the instance's rows are locked.</summary>
    public Task<long> BlockedHeartbeatsAsync() =>
        Admin.ScalarAsync<long>(
            "SELECT count(*) FROM pg_stat_activity " +
            "WHERE datname = current_database() AND wait_event_type = 'Lock'");

    /// <summary>The statements waiting for a lock, each with a key of its own and its age.</summary>
    public async Task<IReadOnlyList<(string Key, double AgeSeconds)>> BlockedStatementsAsync() =>
        [.. (await Admin.RowsAsync(
                "SELECT query_start, extract(epoch FROM clock_timestamp() - query_start) FROM pg_stat_activity " +
                "WHERE datname = current_database() AND wait_event_type = 'Lock'"))
            .Select(row => row.Split('|'))
            .Select(columns => (columns[0], Number(columns[1])))];

    /// <summary>
    /// Logs the end time and the size of every delete statement on the finished tasks, each statement
    /// taking at least the delay.
    /// </summary>
    public async Task RecordCleanerBatchesAsync(double delaySeconds = 0)
    {
        await Admin.ExecuteAsync("CREATE TABLE public.batches (at timestamptz, size int)");
        await Admin.ExecuteAsync(
            "CREATE FUNCTION public.record_batch() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS " +
            "$$ BEGIN INSERT INTO public.batches SELECT clock_timestamp(), count(*) FROM gone; " +
            "RETURN NULL; END $$");
        await Admin.ExecuteAsync(
            "CREATE TRIGGER record_batch AFTER DELETE ON mcptasks.finished_tasks " +
            "REFERENCING OLD TABLE AS gone FOR EACH STATEMENT EXECUTE FUNCTION public.record_batch()");
        if (delaySeconds > 0)
        {
            await Admin.ExecuteAsync(
                "CREATE FUNCTION public.slow() RETURNS trigger LANGUAGE plpgsql AS " +
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"$$ BEGIN PERFORM pg_sleep({delaySeconds}); RETURN NULL; END $$"));
            await Admin.ExecuteAsync(
                "CREATE TRIGGER slow BEFORE DELETE ON mcptasks.finished_tasks " +
                "FOR EACH STATEMENT EXECUTE FUNCTION public.slow()");
        }
    }

    /// <summary>The recorded delete statements that deleted rows, in order.</summary>
    public async Task<IReadOnlyList<(DateTime At, int Size)>> CleanerBatchesAsync() =>
        [.. (await Admin.RowsAsync(
                "SELECT extract(epoch FROM at), size FROM public.batches WHERE size > 0 ORDER BY at"))
            .Select(row => row.Split('|'))
            .Select(columns => (FromEpoch(columns[0]), int.Parse(columns[1], CultureInfo.InvariantCulture)))];

    /// <summary>Nothing to prepare: a row carries the transaction that wrote it.</summary>
    public Task<int> RecordMoveTransactionsAsync() => Admin.ExecuteAsync("SELECT 1");

    /// <summary>The most finished rows one transaction wrote.</summary>
    public Task<long> LargestMoveTransactionAsync() =>
        Admin.ScalarAsync<long>(
            "SELECT max(size) FROM " +
            "(SELECT count(*) AS size FROM mcptasks.finished_tasks GROUP BY xmin::text) AS batches");

    private static string Where(string? where) => where is null ? string.Empty : $" WHERE {where}";

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private static DateTime FromEpoch(string seconds) => DateTime.UnixEpoch.AddSeconds(Number(seconds));
}

/// <summary>An open transaction of another session. Disposing it rolls it back.</summary>
internal sealed class HeldTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public int SessionId => connection.ProcessID;

    public Task<int> ExecuteAsync(string sql) => connection.ExecuteAsync(sql);

    public Task<int> LockRowsAsync(string table, string? where = null) =>
        connection.ExecuteAsync(
            $"SELECT 1 FROM mcptasks.{table}" +
            (where is null ? string.Empty : $" WHERE {where}") + " FOR UPDATE");

    /// <summary>Blocks every statement on the table, reads included.</summary>
    public Task<int> LockTableAsync(string table) =>
        connection.ExecuteAsync($"LOCK TABLE mcptasks.{table} IN ACCESS EXCLUSIVE MODE");

    public Task CommitAsync() => transaction.CommitAsync(Token);

    public Task RollbackAsync() => transaction.RollbackAsync(Token);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
    }
}
