using System.Globalization;
using System.Text.Json.Nodes;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Protocol;

/// <summary>The reply to a call whose task is stored (PRO-019).</summary>
public sealed class StoredTaskReplyTests
{
    private static readonly TimeSpan _ttl = TimeSpan.FromHours(3);

    /// <summary><c>PoolWaitShedThreshold</c> + <c>DataStatementTimeout</c> with their defaults.</summary>
    private static readonly TimeSpan _defaultBound = TimeSpan.FromSeconds(7);

    private static ProtocolHarness Harness(
        TimeSpan? shedThreshold = null, TimeSpan? statementTimeout = null) => new(o =>
    {
        o.TaskTtl = _ttl;
        if (shedThreshold is { } threshold)
        {
            o.PoolWaitShedThreshold = threshold;
        }

        if (statementTimeout is { } timeout)
        {
            o.DataStatementTimeout = timeout;
        }
    });

    /// <summary>The entries that are not the SDK's, which logs every request itself.</summary>
    private static IEnumerable<LogEntry> LibraryEntries(ProtocolHarness harness) =>
        harness.Logs.Entries.Where(
            e => !e.Category.StartsWith("ModelContextProtocol", StringComparison.Ordinal));

    /// <summary>
    /// A reply without the read is normal under load: only <c>Debug</c>, which names the task, and no
    /// exception.
    /// </summary>
    private static LogEntry[] AssertOnlyDebugEntries(ProtocolHarness harness)
    {
        var task = Assert.Single(harness.Enqueued).TaskId;
        Assert.DoesNotContain(LibraryEntries(harness), e => e.Level >= LogLevel.Information);
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Exception is not null);
        var naming = LibraryEntries(harness)
            .Where(e => e.Level == LogLevel.Debug
                && (e.Message.Contains(task.ToString("N"), StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains(task.ToString("D"), StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        Assert.NotEmpty(naming);
        return naming;
    }

    private static DateTimeOffset Time(JsonObject result, string name) =>
        DateTimeOffset.Parse(result[name]!.GetValue<string>(), CultureInfo.InvariantCulture);

    /// <summary>Moves the wall clock during the insert, so that "after the insert" can be told apart.</summary>
    private static void MoveClockDuringTheInsert(ProtocolHarness harness)
    {
        var stored = harness.Provider.OnEnqueue;
        harness.Provider.OnEnqueue = task =>
        {
            harness.Time.JumpWallClock(TimeSpan.FromMinutes(7));
            return stored(task);
        };
    }

    /// <summary>
    /// <paramref name="afterTheInsert"/> is the instance's clock after the insert; by default the clock
    /// now, for a test that has not moved it since.
    /// </summary>
    private static void AssertReplyFromTheInstance(
        ProtocolHarness harness, McpReply reply, DateTimeOffset? afterTheInsert = null)
    {
        var expected = afterTheInsert ?? harness.Time.GetUtcNow();
        var result = reply.Success;
        var task = Assert.Single(harness.Enqueued);
        Assert.Equal("task", result["resultType"]!.GetValue<string>());
        Assert.Equal(task.TaskId.ToString("N"), result["taskId"]!.GetValue<string>());
        Assert.Equal("working", result["status"]!.GetValue<string>());
        Assert.Equal("Queued", result["statusMessage"]!.GetValue<string>());
        Assert.Equal(expected, Time(result, "createdAt"));
        Assert.Equal(expected, Time(result, "lastUpdatedAt"));
        Assert.Equal((long)_ttl.TotalMilliseconds, result["ttlMs"]!.GetValue<long>());
        Assert.True(result.ContainsKey("pollIntervalMs"));
        AssertOnlyDebugEntries(harness);
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Theory]
    [Trait("Req", "PRO-019")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reply_ReadBackFails_IsTheStoredTaskWithTheInstancesClock(bool beforeItsFirstAwait)
    {
        await using var harness = Harness();
        MoveClockDuringTheInsert(harness);
        harness.Reader.OnGet = beforeItsFirstAwait
            ? _ => throw new FakeDbException("read-failure")
            : _ => Task.FromException<TaskSnapshot?>(new InvalidOperationException("read-failure"));

        var reply = await harness.CallToolAsync();

        AssertReplyFromTheInstance(harness, reply);
        Assert.Equal(1, harness.Log.Count(Calls.ReaderGet));

        // The cause, by the failure's message or its type.
        var type = beforeItsFirstAwait ? nameof(FakeDbException) : nameof(InvalidOperationException);
        Assert.Contains(
            AssertOnlyDebugEntries(harness),
            e => e.Message.Contains("read-failure", StringComparison.Ordinal)
                || e.Message.Contains(type, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "PRO-019")]
    public async Task Reply_ReadBackFindsNothing_IsTheStoredTaskWithTheInstancesClock()
    {
        await using var harness = Harness();
        MoveClockDuringTheInsert(harness);
        harness.Reader.OnGet = _ => Task.FromResult<TaskSnapshot?>(null);

        var reply = await harness.CallToolAsync();

        AssertReplyFromTheInstance(harness, reply);
    }

    [Theory]
    [Trait("Req", "PRO-019")]
    [InlineData(3, 8, false)]
    [InlineData(3, 8, true)]
    // One option changed alone moves the bound.
    [InlineData(null, 9, false)]
    [InlineData(6, null, false)]
    public async Task Reply_ReadBackDoesNotEndInTime_IsGivenAfterBothTimeoutsAndTheReadCancelled(
        int? shedSeconds, int? statementSeconds, bool honoursToken)
    {
        // The defaults are 2 s and 5 s.
        var bound = TimeSpan.FromSeconds((shedSeconds ?? 2) + (statementSeconds ?? 5));
        await using var harness = Harness(
            shedSeconds is { } shed ? TimeSpan.FromSeconds(shed) : null,
            statementSeconds is { } statement ? TimeSpan.FromSeconds(statement) : null);
        MoveClockDuringTheInsert(harness);
        var never = new TaskCompletionSource<TaskSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken readToken = default;
        harness.Reader.OnGet = token =>
        {
            readToken = token;
            return honoursToken ? never.Task.WaitAsync(token) : never.Task;
        };
        var call = harness.CallToolAsync();
        await ProtocolHarness.UntilAsync(
            () => harness.Log.Count(Calls.ReaderGet) == 1 && harness.Time.HasTimerDueWithin(bound),
            "the wait for the read-back");

        var afterTheInsert = harness.Time.GetUtcNow();
        harness.Time.Advance(bound - TimeSpan.FromMilliseconds(1));
        var early = await Task.WhenAny(
            call, Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
        Assert.False(early == call, "The call was answered before the bound.");

        harness.Time.Advance(TimeSpan.FromMilliseconds(2));
        var reply = await call;

        AssertReplyFromTheInstance(harness, reply, afterTheInsert);
        await ProtocolHarness.UntilAsync(() => readToken.IsCancellationRequested, "the read to be cancelled");
        never.TrySetResult(null);
    }

    [Fact]
    [Trait("Req", "PRO-019")]
    public async Task Reply_ReadBackEndsJustInTime_CarriesTheStoredTask()
    {
        await using var harness = Harness();
        var read = new TaskCompletionSource<TaskSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Reader.OnGet = _ => read.Task;
        var call = harness.CallToolAsync();
        await ProtocolHarness.UntilAsync(
            () => harness.Log.Count(Calls.ReaderGet) == 1
                && harness.Time.HasTimerDueWithin(_defaultBound),
            "the wait for the read-back");

        harness.Time.Advance(_defaultBound - TimeSpan.FromSeconds(0.1));
        var task = Assert.Single(harness.Enqueued);
        read.SetResult(new ActiveTaskSnapshot(new ActiveTaskRow(
            task.TaskId,
            task.OwnerIssuer,
            task.OwnerSubject,
            ActiveTaskStatus.Queued,
            null,
            task.ToolName,
            task.ToolVersion,
            task.Request,
            null,
            ProtocolHarness.StoredCreatedAt,
            null,
            ProtocolHarness.StoredCreatedAt,
            ProtocolHarness.StoredCreatedAt + TimeSpan.FromHours(2))));
        var result = (await call).Success;

        Assert.Equal(ProtocolHarness.StoredCreatedAt, Time(result, "createdAt"));
        Assert.Equal((long)TimeSpan.FromHours(2).TotalMilliseconds, result["ttlMs"]!.GetValue<long>());
        Assert.DoesNotContain(LibraryEntries(harness), e => e.Level >= LogLevel.Information);
        Assert.DoesNotContain(harness.Logs.Entries, e => e.Exception is not null);
    }

    [Fact]
    [Trait("Req", "PRO-019")]
    public async Task Reply_ReleasingTheInsertsConnectionFails_IsStillTheStoredTask()
    {
        await using var harness = Harness();
        FakeDbConnection? insert = null;
        harness.Provider.OnEnqueueConnection = connection =>
        {
            insert = connection;
            connection.DisposeFailure = new FakeDbException("release-failure");
        };

        var result = (await harness.CallToolAsync()).Success;

        var task = Assert.Single(harness.Enqueued);
        Assert.Equal("task", result["resultType"]!.GetValue<string>());
        Assert.Equal(task.TaskId.ToString("N"), result["taskId"]!.GetValue<string>());
        Assert.NotNull(insert);
        Assert.True(insert.FailedDisposals > 0, "The connection of the insert was never released.");
        Assert.Empty(harness.Metrics.Rejections);
    }

    [Fact]
    [Trait("Req", "PRO-019")]
    public async Task Reply_InsertFails_IsAnInternalErrorAndNoRefusal()
    {
        await using var harness = Harness();
        harness.Provider.OnEnqueue = _ => Task.FromException(new FakeDbException("insert-failure"));

        var reply = await harness.CallToolAsync();

        Assert.Equal(-32603, reply.Code);
        Assert.Null(reply.Data?["retryAfterSeconds"]);
        Assert.Empty(harness.Metrics.Rejections);
        Assert.Equal(0, harness.Log.Count(Calls.ReaderGet));
    }

    [Theory]
    [Trait("Req", "PRO-019")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reply_RequestCancelledDuringTheReadBack_IsNotASuccess(bool honoursToken)
    {
        await using var harness = Harness();
        var never = new TaskCompletionSource<TaskSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken readToken = default;
        harness.Reader.OnGet = token =>
        {
            readToken = token;
            return honoursToken ? never.Task.WaitAsync(token) : never.Task;
        };
        var call = harness.CallToolAsync();
        await ProtocolHarness.UntilAsync(
            () => harness.Log.Count(Calls.ReaderGet) == 1
                && harness.Time.HasTimerDueWithin(_defaultBound),
            "the wait for the read-back");

        await harness.Connection.CancelRequestAsync(harness.Connection.LastRequestId);
        await ProtocolHarness.UntilAsync(() => readToken.IsCancellationRequested, "the cancellation");
        harness.Time.Advance(_defaultBound + TimeSpan.FromSeconds(1));
        var first = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

        // No reply at all, or an error.
        if (first == call)
        {
            Assert.Null((await call).Result);
        }

        never.TrySetResult(null);
    }
}
