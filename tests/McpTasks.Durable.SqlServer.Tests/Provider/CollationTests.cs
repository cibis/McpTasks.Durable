using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.SqlServer.Tests.Provider;

/// <summary>
/// Text compared by code point and never cut. The server's default collation ignores case, and SQL
/// Server's comparison ignores trailing spaces.
/// </summary>
public sealed class CollationTests(SqlServerServer server) : IServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "SQL-015")]
    [Trait("Req", "STO-015")]
    [InlineData("https://issuer.test", "Alice")]
    [InlineData("https://issuer.test", "ALICE")]
    [InlineData("https://issuer.test", "alice ")]
    [InlineData("https://issuer.test", "alice   ")]
    [InlineData("HTTPS://issuer.test", "alice")]
    [InlineData("https://issuer.test ", "alice")]
    public async Task OwnerThatDiffersInCaseOrTrailingSpaces_CannotReadOrAnswerTheTask(
        string issuer, string subject)
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var task = await db.ClaimNewAsync(instance);
        var request = Guid.NewGuid();
        await db.AskAsync(task, instance, request);
        var ended = await db.EnqueueAsync();
        await db.MoveAsync(ended);
        await db.EnqueueAsync();
        await using var connection = await db.OpenAsync();

        Assert.Null(await db.ReadAsync(task, subject, issuer));
        Assert.Null(await db.ReadAsync(ended, subject, issuer));
        Assert.Null(await db.Reader.GetAsync(task, issuer, subject, Token));
        Assert.Equal(
            AnswerWriteOutcome.TaskNotActive,
            await db.Dialect.WriteAnswerAsync(
                connection, task, request, issuer, subject, new byte[] { 9 }, Token));
        Assert.Empty(
            await db.Statements.ReadOutstandingInputRequestsAsync(connection, task, issuer, subject, Token));
        Assert.Equal(0, await db.Statements.CountQueuedTasksAsync(connection, issuer, subject, Token));
        Assert.Equal(1, await db.CountAsync("input_requests", "answered_at IS NULL"));
    }

    [Theory]
    [Trait("Req", "SQL-015")]
    [InlineData("alice ")]
    [InlineData("Alice")]
    public async Task TaskOfAnOwnerThatDiffersInCaseOrTrailingSpaces_IsNotTheOtherOnes(string subject)
    {
        await using var db = await CreateAsync(server);
        var task = await db.EnqueueAsync(subject);
        await using var connection = await db.OpenAsync();

        Assert.Null(await db.ReadAsync(task, Alice));
        Assert.NotNull(await db.ReadAsync(task, subject));
        Assert.Equal(0, await db.Statements.CountQueuedTasksAsync(connection, Issuer, Alice, Token));
        Assert.Equal(1, await db.Statements.CountQueuedTasksAsync(connection, Issuer, subject, Token));
    }

    [Theory]
    [Trait("Req", "SQL-015")]
    [InlineData("Tool-A")]
    [InlineData("TOOL-A")]
    [InlineData("tool-a ")]
    public async Task Claim_OfAToolNameThatDiffersInCaseOrTrailingSpaces_TakesNothing(string tool)
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        await db.EnqueueAsync();

        var claim = await db.ClaimAsync(instance, 16, tool);

        Assert.Empty(claim.Tasks);
        Assert.Equal(1, await db.CountAsync("active_tasks", "status = 'queued'"));
    }

    [Fact]
    [Trait("Req", "SQL-015")]
    public async Task Enqueue_WithTheLongestValues_StoresThemWhole()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var issuer = new string('i', 400);
        var subject = new string('s', 400);
        var tool = new string('t', 256);
        var version = new string('v', 256);

        var task = await EnqueueAsync(db, issuer, subject, tool, version);

        Assert.NotNull(await db.ReadAsync(task, subject, issuer));
        var claimed = Assert.Single((await db.ClaimAsync(instance, 16, tool)).Tasks);
        Assert.Equal((tool, version), (claimed.ToolName, claimed.ToolVersion));
        // A longer value is another value: it is not cut to one that matches.
        Assert.Null(await db.ReadAsync(task, subject + "x", issuer));
        Assert.Null(await db.ReadAsync(task, subject, issuer + "x"));
        await db.MoveAsync(task);
        Assert.Null(await db.ReadAsync(task, subject + "x", issuer));
        Assert.NotNull(await db.ReadAsync(task, subject, issuer));
    }

    [Theory]
    [Trait("Req", "SQL-015")]
    [InlineData(401, 1, 1, 1, 'x')]
    [InlineData(1, 401, 1, 1, 'x')]
    [InlineData(1, 1, 257, 1, 'x')]
    [InlineData(1, 1, 1, 257, 'x')]
    [InlineData(401, 1, 1, 1, ' ')]
    [InlineData(1, 401, 1, 1, ' ')]
    [InlineData(1, 1, 257, 1, ' ')]
    [InlineData(1, 1, 1, 257, ' ')]
    public async Task Enqueue_WithAValueTooLong_IsRefusedAndStoresNothing(
        int issuer, int subject, int tool, int version, char last)
    {
        await using var db = await CreateAsync(server);
        static string Value(int length, char end) => new string('a', length - 1) + (length > 1 ? end : 'a');

        await Assert.ThrowsAnyAsync<Exception>(() => EnqueueAsync(
            db, Value(issuer, last), Value(subject, last), Value(tool, last), Value(version, last)));

        Assert.Equal(0, await db.CountAsync("active_tasks"));
    }

    [Fact]
    [Trait("Req", "SQL-015")]
    public async Task Claim_WithAToolNameTooLong_DoesNotClaimTheTaskOfItsBeginning()
    {
        await using var db = await CreateAsync(server);
        var instance = await db.RegisterAsync();
        var tool = new string('t', 256);
        await db.EnqueueAsync(tool: tool);

        // Refusing the call and claiming nothing are both right; cutting the name is not.
        await Record.ExceptionAsync(() => db.ClaimAsync(instance, 16, tool + "x"));

        Assert.Equal(1, await db.CountAsync("active_tasks", "status = 'queued'"));
    }

    private static async Task<Guid> EnqueueAsync(
        ProviderDatabase db, string issuer, string subject, string tool, string version)
    {
        var id = StorageIds.NewTaskId();
        await using var connection = await db.OpenAsync();
        await db.Dialect.EnqueueAsync(
            connection, new NewTask(id, issuer, subject, tool, version, new byte[] { 1 }, Hour), Token);
        return id;
    }
}
