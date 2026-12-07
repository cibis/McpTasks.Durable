using Microsoft.Data.SqlClient;

namespace McpTasks.Durable.SqlServer.Tests.Schema;

/// <summary>What the schema scripts leave in the database, as applied by <c>migrate</c>.</summary>
public sealed class SchemaTests(SqlServerServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "STO-001")]
    [Trait("Req", "SQL-005")]
    [InlineData("instances", "claims_15m,dead_reason,instance_id,labels,lease_expires_at,seq,state")]
    [InlineData(
        "active_tasks",
        "claimed_at,created_at,expires_at,instance_id,owner_issuer,owner_subject,queued_at,request," +
        "seq,status,status_message,task_id,tool_name,tool_version")]
    [InlineData("input_requests", "answer,answered_at,delivered_at,request,request_id,seq,task_id")]
    [InlineData(
        "finished_tasks",
        "created_at,delete_after,ended_at,instance_id,owner_issuer,owner_subject,queued_ms,result," +
        "result_expires_at,run_ms,seq,status,status_message,task_id,terminal_reason,tool_name")]
    public async Task Table_AfterMigrate_HasTheColumnsOfTheDataModelAndTheSequence(string table, string columns)
    {
        await using var admin = await MigratedAsync();

        var found = await admin.RowsAsync(
            $"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID('mcptasks.{table}')");

        Assert.Equal(columns.Split(','), found.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "STO-001")]
    public async Task Schema_AfterMigrate_HasExactlyTheFourTables()
    {
        await using var admin = await MigratedAsync();

        var tables = await admin.RowsAsync(
            "SELECT name FROM sys.objects WHERE schema_id = SCHEMA_ID('mcptasks') AND type IN ('U', 'V', 'SN')");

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
            "SELECT OBJECT_NAME(f.parent_object_id), c.name, OBJECT_NAME(f.referenced_object_id), " +
            "f.delete_referential_action_desc FROM sys.foreign_keys f " +
            "JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id " +
            "JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id");

        Assert.Equal(["input_requests|task_id|active_tasks|CASCADE"], keys);
    }

    [Fact]
    [Trait("Req", "STO-002")]
    [Trait("Req", "SQL-004")]
    public async Task FinishedTasks_AfterMigrate_HasNoTriggersOrCheckConstraints()
    {
        await using var admin = await MigratedAsync();

        Assert.Equal(0, await admin.ScalarAsync<int>(
            "SELECT (SELECT COUNT(*) FROM sys.triggers WHERE parent_id = OBJECT_ID('mcptasks.finished_tasks')) + " +
            "(SELECT COUNT(*) FROM sys.check_constraints " +
            "WHERE parent_object_id = OBJECT_ID('mcptasks.finished_tasks'))"));
    }

    [Theory]
    [Trait("Req", "STO-003")]
    [Trait("Req", "SQL-005")]
    [InlineData("active_tasks", "ix_active_queue", "queued_at", "([status]='queued')")]
    [InlineData("active_tasks", "ix_active_owner_q", "owner_issuer,owner_subject", "([status]='queued')")]
    [InlineData("active_tasks", "ix_active_instance", "instance_id", "([instance_id] IS NOT NULL)")]
    [InlineData("active_tasks", "ix_active_expires", "expires_at", "")]
    [InlineData(
        "input_requests", "ix_input_pending", "task_id", "([answered_at] IS NOT NULL AND [delivered_at] IS NULL)")]
    [InlineData("input_requests", "ix_input_task", "task_id", "")]
    [InlineData("finished_tasks", "ix_finished_delete", "delete_after", "")]
    public async Task Index_AfterMigrate_ExistsUnderItsNameWithItsPredicate(
        string table, string name, string columns, string predicate)
    {
        await using var admin = await MigratedAsync();

        var index = await admin.RowsAsync(
            "SELECT filter_definition, is_disabled FROM sys.indexes " +
            $"WHERE object_id = OBJECT_ID('mcptasks.{table}') AND name = '{name}'");

        // The server writes a string literal with or without the Unicode prefix, as it was typed.
        Assert.Equal([$"{predicate}|False"], index.Select(row => row.Replace("N'", "'", StringComparison.Ordinal)));
        Assert.Equal(columns, await KeyColumnsAsync(admin, table, $"i.name = '{name}'"));
    }

    [Fact]
    [Trait("Req", "SQL-005")]
    public async Task QueueIndex_AfterMigrate_IncludesTheToolNameAndIsOptimisedForSequentialKeys()
    {
        await using var admin = await MigratedAsync();

        Assert.Equal(["True"], await admin.RowsAsync(
            "SELECT optimize_for_sequential_key FROM sys.indexes " +
            "WHERE object_id = OBJECT_ID('mcptasks.active_tasks') AND name = 'ix_active_queue'"));
        Assert.Equal(["tool_name"], await admin.RowsAsync(
            "SELECT c.name FROM sys.indexes i " +
            "JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id " +
            "JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id " +
            "WHERE i.object_id = OBJECT_ID('mcptasks.active_tasks') AND i.name = 'ix_active_queue' " +
            "AND k.is_included_column = 1 AND c.name = 'tool_name'"));
    }

    [Fact]
    [Trait("Req", "STO-017")]
    public async Task StatusMessage_AfterMigrate_IsInNoIndex()
    {
        await using var admin = await MigratedAsync();

        Assert.Equal(0, await admin.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.index_columns k " +
            "JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id " +
            "JOIN sys.tables t ON t.object_id = k.object_id " +
            "WHERE t.schema_id = SCHEMA_ID('mcptasks') AND c.name = 'status_message'"));
    }

    [Fact]
    [Trait("Req", "SQL-005")]
    public async Task IdColumns_AfterMigrate_AreUniqueIdentifiers()
    {
        await using var admin = await MigratedAsync();

        var columns = await ColumnTypesAsync(admin, "c.name IN ('task_id', 'request_id', 'instance_id')");

        // instances; active_tasks (two); input_requests (two); finished_tasks (two).
        Assert.Equal(7, columns.Count);
        Assert.All(columns, column => Assert.Contains("|uniqueidentifier|", column, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "SQL-005")]
    public async Task TimeColumns_AfterMigrate_AreDateTime2WithSixDigits()
    {
        await using var admin = await MigratedAsync();

        var columns = await ColumnTypesAsync(
            admin, "c.name LIKE '%[_]at' OR c.name = 'delete_after'");

        Assert.Equal(11, columns.Count);
        Assert.All(columns, column => Assert.EndsWith("|datetime2|6", column, StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "SQL-005")]
    [InlineData("instances", "instance_id", "seq")]
    [InlineData("active_tasks", "task_id", "seq")]
    [InlineData("input_requests", "request_id", "seq")]
    [InlineData("finished_tasks", "task_id", "delete_after,seq")]
    public async Task Table_AfterMigrate_HasANonclusteredKeyAndIsClusteredOnItsSequence(
        string table, string key, string clustered)
    {
        await using var admin = await MigratedAsync();

        Assert.Equal(["NONCLUSTERED"], await admin.RowsAsync(
            $"SELECT type_desc FROM sys.indexes WHERE object_id = OBJECT_ID('mcptasks.{table}') " +
            "AND is_primary_key = 1"));
        Assert.Equal(key, await KeyColumnsAsync(admin, table, "i.is_primary_key = 1"));
        Assert.Equal(clustered, await KeyColumnsAsync(admin, table, "i.type = 1"));
        Assert.Equal(["bigint|True"], await admin.RowsAsync(
            "SELECT TYPE_NAME(user_type_id), is_identity FROM sys.columns " +
            $"WHERE object_id = OBJECT_ID('mcptasks.{table}') AND name = 'seq'"));
    }

    [Theory]
    [Trait("Req", "SQL-009")]
    [InlineData("active_tasks")]
    [InlineData("input_requests")]
    [InlineData("finished_tasks")]
    public async Task LockEscalation_AfterMigrate_IsDisabled(string table)
    {
        await using var admin = await MigratedAsync();

        Assert.Equal(["DISABLE"], await admin.RowsAsync(
            $"SELECT lock_escalation_desc FROM sys.tables WHERE object_id = OBJECT_ID('mcptasks.{table}')"));
    }

    [Fact]
    [Trait("Req", "SQL-011")]
    [Trait("Req", "STO-006")]
    [Trait("Req", "STO-007")]
    public async Task SchemaVersion_AsTheApplicationLogin_IsReturnedByTheFunction()
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = await Probe.OpenAsync(database.App);

        // The version is the number of the last script; scripts are numbered from 1.
        Assert.True(await app.ScalarAsync<int>("SELECT mcptasks.schema_version()") >= 1);
    }

    private static Task<IReadOnlyList<string>> ColumnTypesAsync(SqlConnection admin, string which) =>
        admin.RowsAsync(
            "SELECT CONCAT(t.name, '.', c.name), TYPE_NAME(c.user_type_id), c.scale FROM sys.columns c " +
            "JOIN sys.tables t ON t.object_id = c.object_id " +
            $"WHERE t.schema_id = SCHEMA_ID('mcptasks') AND ({which})");

    private static async Task<string> KeyColumnsAsync(SqlConnection admin, string table, string index) =>
        string.Join(
            ',',
            await admin.RowsAsync(
                "SELECT c.name FROM sys.indexes i " +
                "JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id " +
                "JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id " +
                $"WHERE i.object_id = OBJECT_ID('mcptasks.{table}') AND {index} AND k.key_ordinal > 0 " +
                "ORDER BY k.key_ordinal"));

    private async Task<SqlConnection> MigratedAsync()
    {
        var database = await server.CreateDatabaseAsync();
        Token.ThrowIfCancellationRequested();
        return await Probe.OpenAsync(database.Admin);
    }
}
