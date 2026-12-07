using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace McpTasks.Durable.PostgreSql.Tests.Schema;

/// <summary>What the schema scripts leave in the database, as applied by <c>migrate</c>.</summary>
public sealed class SchemaTests(PostgreSqlServer server) : IClassFixture<PostgreSqlServer>
{
    [Theory]
    [Trait("Req", "STO-001")]
    [InlineData("instances", "claims_15m,dead_reason,instance_id,labels,lease_expires_at,state")]
    [InlineData(
        "active_tasks",
        "claimed_at,created_at,expires_at,instance_id,owner_issuer,owner_subject,queued_at,request," +
        "status,status_message,task_id,tool_name,tool_version")]
    [InlineData("input_requests", "answer,answered_at,delivered_at,request,request_id,task_id")]
    [InlineData(
        "finished_tasks",
        "created_at,delete_after,ended_at,instance_id,owner_issuer,owner_subject,queued_ms,result," +
        "result_expires_at,run_ms,status,status_message,task_id,terminal_reason,tool_name")]
    public async Task Table_AfterMigrate_HasExactlyTheColumnsOfTheDataModel(string table, string columns)
    {
        await using var admin = await MigratedAsync();

        var found = await admin.RowsAsync(
            "SELECT column_name FROM information_schema.columns " +
            "WHERE table_schema = 'mcptasks' AND table_name = $1",
            table);

        Assert.Equal(columns.Split(','), found.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "STO-001")]
    public async Task Schema_AfterMigrate_HasExactlyTheFourTables()
    {
        await using var admin = await MigratedAsync();

        var tables = await admin.RowsAsync(
            "SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = 'mcptasks' AND c.relkind IN ('r', 'p', 'v', 'm', 'f')");

        Assert.Equal(
            ["active_tasks", "finished_tasks", "input_requests", "instances"],
            tables.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "STO-002")]
    public async Task ForeignKeys_AfterMigrate_AreOnlyTheCascadingOneOfInputRequests()
    {
        await using var admin = await MigratedAsync();

        var keys = await admin.RowsAsync(
            "SELECT c.conrelid::regclass::text, a.attname, c.confrelid::regclass::text, c.confdeltype::text " +
            "FROM pg_constraint c " +
            "JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = ANY (c.conkey) " +
            "WHERE c.contype = 'f' AND c.connamespace = 'mcptasks'::regnamespace");

        Assert.Equal(["mcptasks.input_requests|task_id|mcptasks.active_tasks|c"], keys);
    }

    [Fact]
    [Trait("Req", "STO-002")]
    public async Task FinishedTasks_AfterMigrate_HasNoTriggersOrCheckConstraints()
    {
        await using var admin = await MigratedAsync();

        Assert.Equal(0, await admin.ScalarAsync<long>(
            "SELECT count(*) FROM pg_trigger WHERE tgrelid = 'mcptasks.finished_tasks'::regclass"));
        Assert.Equal(0, await admin.ScalarAsync<long>(
            "SELECT count(*) FROM pg_constraint " +
            "WHERE conrelid = 'mcptasks.finished_tasks'::regclass AND contype IN ('c', 'f')"));
    }

    [Theory]
    [Trait("Req", "STO-003")]
    [InlineData("active_tasks", "queued_at", "status;'queued'")]
    [InlineData("active_tasks", "owner_issuer,owner_subject", "status;'queued'")]
    [InlineData("active_tasks", "instance_id", "instance_id IS NOT NULL")]
    [InlineData("active_tasks", "expires_at", "")]
    [InlineData("input_requests", "task_id", "answered_at IS NOT NULL;delivered_at IS NULL")]
    [InlineData("input_requests", "task_id", "")]
    [InlineData("finished_tasks", "delete_after", "")]
    public async Task Index_AfterMigrate_ExistsWithItsPredicate(string table, string columns, string predicate)
    {
        await using var admin = await MigratedAsync();

        var indexes = await IndexesAsync(admin, table);

        var expected = predicate.Split(';', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(
            indexes,
            index => index.Columns == columns
                && (expected.Length == 0
                    ? index.Predicate.Length == 0
                    : expected.All(part => index.Predicate.Contains(part, StringComparison.Ordinal))));
    }

    [Fact]
    [Trait("Req", "STO-003")]
    public async Task InputTaskIndex_AfterMigrate_IsAFullIndexOnTaskId()
    {
        await using var admin = await MigratedAsync();

        var index = Assert.Single(
            await IndexesAsync(admin, "input_requests"), index => index.Name == "ix_input_task");

        Assert.Equal(("task_id", string.Empty), (index.Columns, index.Predicate));
    }

    [Fact]
    [Trait("Req", "STO-017")]
    public async Task StatusMessage_AfterMigrate_IsInNoIndex()
    {
        await using var admin = await MigratedAsync();

        var definitions = await admin.RowsAsync(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = 'mcptasks'");

        Assert.NotEmpty(definitions);
        Assert.DoesNotContain(
            definitions, definition => definition.Contains("status_message", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "PG-003")]
    [InlineData(
        "active_tasks",
        "autovacuum_analyze_scale_factor=0,autovacuum_analyze_threshold=1000," +
        "autovacuum_vacuum_cost_delay=0,autovacuum_vacuum_scale_factor=0," +
        "autovacuum_vacuum_threshold=1000,fillfactor=70")]
    [InlineData("input_requests", "autovacuum_vacuum_scale_factor=0,autovacuum_vacuum_threshold=500")]
    public async Task StorageParameters_AfterMigrate_AreThoseForQueueChurn(string table, string parameters)
    {
        await using var admin = await MigratedAsync();

        var found = await admin.RowsAsync(
            "SELECT unnest(c.reloptions) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = 'mcptasks' AND c.relname = $1",
            table);

        Assert.Equal(parameters.Split(','), found.Order(StringComparer.Ordinal));
    }

    [Theory]
    [Trait("Req", "PG-004")]
    [InlineData("idle_in_transaction_session_timeout", "10s")]
    [InlineData("statement_timeout", "5s")]
    [Trait("Req", "PG-005")]
    public async Task ApplicationRole_LoggingIn_GetsTheRoleSettings(string setting, string expected)
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = await Probe.OpenAsync(database.App);

        Assert.Equal(expected, await app.ScalarAsync<string>("SELECT current_setting($1)", setting));
    }

    [Theory]
    [Trait("Req", "PG-004")]
    [InlineData("instances")]
    [InlineData("active_tasks")]
    [InlineData("input_requests")]
    [InlineData("finished_tasks")]
    public async Task ApplicationRole_OnEveryTable_ReadsAndWrites(string table)
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = await Probe.OpenAsync(database.App);

        await app.ExecuteAsync($"SELECT * FROM mcptasks.{table}");
        await app.ExecuteAsync($"DELETE FROM mcptasks.{table} WHERE false");
        Assert.True(await app.ScalarAsync<bool>(
            "SELECT has_table_privilege($1, 'INSERT') AND has_table_privilege($1, 'UPDATE')",
            $"mcptasks.{table}"));
    }

    [Fact]
    [Trait("Req", "PG-005")]
    public async Task Migrate_WithAnotherDataStatementTimeout_ChangesItForNewSessions()
    {
        var database = await server.CreateDatabaseAsync();
        try
        {
            var exitCode = await PostgreSqlServer.MigrateAsync(
                database.Admin, options => options.DataStatementTimeout = TimeSpan.FromSeconds(7));

            Assert.Equal(0, exitCode);
            var fresh = new NpgsqlConnectionStringBuilder(database.App) { Pooling = false };
            await using var app = await Probe.OpenAsync(fresh.ConnectionString);
            Assert.Equal("7s", await app.ScalarAsync<string>("SHOW statement_timeout"));
        }
        finally
        {
            Assert.Equal(0, await PostgreSqlServer.MigrateAsync(database.Admin));
        }
    }

    [Fact]
    [Trait("Req", "PG-009")]
    [Trait("Req", "STO-006")]
    [Trait("Req", "STO-007")]
    public async Task SchemaVersion_AsTheApplicationRole_IsReturnedByTheFunction()
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = await Probe.OpenAsync(database.App);

        // The version is the number of the last script; scripts are numbered from 1.
        Assert.True(await app.ScalarAsync<int>("SELECT mcptasks.schema_version()::int") >= 1);
    }

    [Fact]
    [Trait("Req", "PG-009")]
    [Trait("Req", "STO-036")]
    [Trait("Req", "HST-036")]
    public async Task Migrate_RunAgain_SucceedsAndKeepsVersionAndRows()
    {
        var database = await server.CreateDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        var version = await admin.ScalarAsync<int>("SELECT mcptasks.schema_version()::int");
        await admin.ExecuteAsync(
            "INSERT INTO mcptasks.instances (instance_id, state, lease_expires_at, claims_15m) " +
            "VALUES (gen_random_uuid(), 'active', now(), 0)");

        var exitCode = await PostgreSqlServer.MigrateAsync(database.Admin);

        Assert.Equal(0, exitCode);
        Assert.Equal(version, await admin.ScalarAsync<int>("SELECT mcptasks.schema_version()::int"));
        Assert.Equal(1, await admin.ScalarAsync<long>("SELECT count(*) FROM mcptasks.instances"));
    }

    [Fact]
    [Trait("Req", "PG-009")]
    [Trait("Req", "STO-036")]
    public async Task Migrate_OnANewerSchema_ChangesNothing()
    {
        var database = await server.CreateDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        await admin.ExecuteAsync(
            "CREATE OR REPLACE FUNCTION mcptasks.schema_version() RETURNS integer " +
            "LANGUAGE sql STABLE AS 'SELECT 999'");
        await admin.ExecuteAsync("DROP INDEX mcptasks.ix_input_task");

        var exitCode = await PostgreSqlServer.MigrateAsync(database.Admin);

        Assert.Equal(0, exitCode);
        Assert.Equal(999, await admin.ScalarAsync<int>("SELECT mcptasks.schema_version()::int"));
        Assert.Null(await admin.ScalarAsync<string>("SELECT to_regclass('mcptasks.ix_input_task')::text"));
    }

    [Fact]
    [Trait("Req", "PG-009")]
    [Trait("Req", "STO-036")]
    public async Task Migrate_SeveralAtOnce_AllSucceed()
    {
        var database = await server.CreateEmptyDatabaseAsync();

        var exitCodes = await Task.WhenAll(
            Enumerable.Range(0, 5).Select(_ => PostgreSqlServer.MigrateAsync(database.Admin)));

        Assert.All(exitCodes, exitCode => Assert.Equal(0, exitCode));
    }

    [Fact]
    [Trait("Req", "PG-009")]
    [Trait("Req", "STO-036")]
    [Trait("Req", "HST-036")]
    public async Task Migrate_FailingPartWay_ReturnsNonZeroAndLeavesNoPartOfTheSchema()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        // A finished_tasks of another shape: some later statement of the scripts cannot succeed.
        await admin.ExecuteAsync("CREATE SCHEMA mcptasks");
        await admin.ExecuteAsync("CREATE TABLE mcptasks.finished_tasks (unrelated integer)");

        var exitCode = await PostgreSqlServer.MigrateAsync(database.Admin);

        Assert.NotEqual(0, exitCode);
        Assert.Equal(
            ["finished_tasks"],
            await admin.RowsAsync(
                "SELECT relname FROM pg_class " +
                "WHERE relnamespace = 'mcptasks'::regnamespace AND relkind = 'r'"));
        Assert.Null(await admin.ScalarAsync<string>("SELECT to_regproc('mcptasks.schema_version')::text"));
    }

    [Fact]
    [Trait("Req", "PG-008")]
    public async Task OldestTransactionFunction_Privileges_AreTheApplicationRoleAndNotPublic()
    {
        var database = await server.CreateDatabaseAsync();
        await using var admin = await Probe.OpenAsync(database.Admin);
        await admin.ExecuteAsync("CREATE ROLE other_role NOLOGIN");
        const string Sql =
            "SELECT has_function_privilege($1, 'mcptasks.oldest_xact_age_seconds()', 'EXECUTE')";

        Assert.True(await admin.ScalarAsync<bool>(Sql, "mcptasks_app"));
        Assert.False(await admin.ScalarAsync<bool>(Sql, "other_role"));
        Assert.False(await admin.ScalarAsync<bool>(
            "SELECT pg_has_role('mcptasks_app', 'pg_read_all_stats', 'MEMBER')"));
    }

    private static async Task<IReadOnlyList<(string Name, string Columns, string Predicate)>> IndexesAsync(
        NpgsqlConnection admin, string table)
    {
        var rows = await admin.RowsAsync(
            "SELECT i.relname, " +
            "  (SELECT string_agg(a.attname, ',' ORDER BY k.ord) " +
            "     FROM unnest(x.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord) " +
            "     JOIN pg_attribute a ON a.attrelid = x.indrelid AND a.attnum = k.attnum " +
            "    WHERE k.ord <= x.indnkeyatts), " +
            "  replace(replace(coalesce(pg_get_expr(x.indpred, x.indrelid), ''), '::text', ''), '(status)', 'status') " +
            "FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid " +
            "WHERE x.indrelid = ('mcptasks.' || $1)::regclass",
            table);
        return [.. rows.Select(row => row.Split('|')).Select(parts => (parts[0], parts[1], parts[2]))];
    }

    private async Task<NpgsqlConnection> MigratedAsync()
    {
        var database = await server.CreateDatabaseAsync();
        return await Probe.OpenAsync(database.Admin);
    }
}
