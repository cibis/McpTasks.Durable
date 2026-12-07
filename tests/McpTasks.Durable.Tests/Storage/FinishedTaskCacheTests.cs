using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Tests.Fakes;

namespace McpTasks.Durable.Tests.Storage;

public sealed class FinishedTaskCacheTests
{
    private const int _kibibyte = 1024;
    private const int _mebibyte = 1024 * 1024;

    // An entry of this result length costs exactly 1 MiB, so 64 of them fill the cache.
    private const int _resultOfAMebibyteEntry = _mebibyte - _kibibyte;

    [Fact]
    [Trait("Req", "STO-020")]
    public async Task Cache_FinishedTaskReadAgain_IsServedFromMemory()
    {
        await using var harness = new TaskReaderHarness();
        var stored = TaskReaderHarness.Finished();
        var id = harness.Store(stored);
        await harness.GetAsync(id);
        var connections = harness.Log.Count(Calls.OpenConnection);

        var task = await harness.GetAsync(id);

        var finished = Assert.IsType<FinishedTaskSnapshot>(task);
        Assert.Equal(id, finished.Row.TaskId);
        Assert.Equal(stored.Row.Result?.ToArray(), finished.Row.Result?.ToArray());
        Assert.Equal(1, harness.DatabaseReads);
        Assert.Equal(connections, harness.Log.Count(Calls.OpenConnection));
    }

    [Fact]
    [Trait("Req", "STO-020")]
    public async Task Cache_ReadFromTheDatabaseThenFromMemory_CountsOneMissAndEveryHit()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished());

        await harness.GetAsync(id);
        Assert.Equal((1, 0), (harness.Log.Count(Calls.CacheMiss), harness.Log.Count(Calls.CacheHit)));

        await harness.GetAsync(id);
        await harness.GetAsync(id);

        Assert.Equal((1, 2), (harness.Log.Count(Calls.CacheMiss), harness.Log.Count(Calls.CacheHit)));
    }

    [Fact]
    [Trait("Req", "STO-020")]
    public async Task Cache_ActiveOrUnknownTaskRead_CountsNeitherHitNorMiss()
    {
        await using var harness = new TaskReaderHarness();
        var active = harness.Store(TaskReaderHarness.Active(ActiveTaskStatus.Working));

        await harness.GetAsync(active);
        await harness.GetAsync(StorageIds.NewTaskId());

        Assert.Equal(0, harness.Log.Count(Calls.CacheHit));
        Assert.Equal(0, harness.Log.Count(Calls.CacheMiss));
    }

    [Fact]
    [Trait("Req", "STO-020")]
    public async Task Cache_EntriesCostingExactlyItsBound_AreAllKept()
    {
        await using var harness = new TaskReaderHarness();
        var ids = await FillAsync(harness, 64, _resultOfAMebibyteEntry);

        foreach (var id in ids)
        {
            await harness.GetAsync(id);
        }

        Assert.Equal(64, harness.DatabaseReads);
    }

    [Fact]
    [Trait("Req", "STO-020")]
    public async Task Cache_OneEntryMoreThanFits_DropsTheLeastRecentlyUsedOne()
    {
        await using var harness = new TaskReaderHarness();
        var ids = await FillAsync(harness, 64, _resultOfAMebibyteEntry);
        await harness.GetAsync(ids[0]); // now the second one is the least recently used
        var added = (await FillAsync(harness, 1, _resultOfAMebibyteEntry))[0];
        Assert.Equal(65, harness.DatabaseReads);

        foreach (var kept in ids.Where((_, i) => i != 1).Append(added))
        {
            await harness.GetAsync(kept);
        }

        Assert.Equal(65, harness.DatabaseReads);

        await harness.GetAsync(ids[1]);

        Assert.Equal(66, harness.DatabaseReads);
    }

    [Fact]
    [Trait("Req", "STO-020")]
    public async Task Cache_EachEntry_CostsOneKibibyteOnTopOfItsResult()
    {
        await using var harness = new TaskReaderHarness();

        // 64 results of 1 MiB would fit 64 MiB; their entries do not.
        var ids = await FillAsync(harness, 64, _mebibyte);
        await harness.GetAsync(ids[0]);

        Assert.Equal(65, harness.DatabaseReads);
    }

    [Theory]
    [Trait("Req", "STO-020")]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Cache_EntriesWithoutAResultBytes_StillCostOneKibibyteEach(int? resultLength)
    {
        await using var harness = new TaskReaderHarness();
        const int fitting = 64 * _kibibyte;
        var ids = await FillAsync(harness, fitting, resultLength);
        await harness.GetAsync(ids[0]);
        Assert.Equal(fitting, harness.DatabaseReads);

        await FillAsync(harness, 1, resultLength); // drops the second one
        await harness.GetAsync(ids[1]);

        Assert.Equal(fitting + 2, harness.DatabaseReads);
    }

    [Fact]
    [Trait("Req", "STO-021")]
    public async Task Cache_JustBeforeResultExpiry_StillServesTheEntry()
    {
        await using var harness = new TaskReaderHarness();
        var lifetime = TimeSpan.FromMinutes(10);
        var id = harness.Store(TaskReaderHarness.Finished(lifetime: lifetime));
        await harness.GetAsync(id);

        harness.Time.Advance(lifetime - TimeSpan.FromTicks(1));

        Assert.NotNull(await harness.GetAsync(id));
        Assert.Equal(1, harness.DatabaseReads);
    }

    [Fact]
    [Trait("Req", "STO-021")]
    public async Task Cache_AtResultExpiry_NoLongerServesTheEntry()
    {
        await using var harness = new TaskReaderHarness();
        var lifetime = TimeSpan.FromMinutes(10);
        var id = harness.Store(TaskReaderHarness.Finished(lifetime: lifetime));
        await harness.GetAsync(id);
        harness.Delete(id); // the database no longer returns an expired result

        harness.Time.Advance(lifetime);

        Assert.Null(await harness.GetAsync(id));
        Assert.Equal(2, harness.DatabaseReads);
    }

    [Fact]
    [Trait("Req", "STO-021")]
    public async Task Cache_HitsDuringTheLifetime_DoNotExtendIt()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished(lifetime: TimeSpan.FromMinutes(10)));
        await harness.GetAsync(id);
        harness.Time.Advance(TimeSpan.FromMinutes(9));
        await harness.GetAsync(id);
        harness.Delete(id);

        harness.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(await harness.GetAsync(id));
    }

    [Fact]
    [Trait("Req", "STO-021")]
    public async Task Cache_SlowRead_MeasuresTheLifetimeFromBeforeTheRead()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished(lifetime: TimeSpan.FromSeconds(10)));
        var read = harness.Provider.OnRead;
        harness.Provider.OnRead = (taskId, issuer, subject) =>
        {
            var found = read(taskId, issuer, subject);
            harness.Time.Advance(TimeSpan.FromSeconds(4));
            return found;
        };
        await harness.GetAsync(id);
        harness.Provider.OnRead = read;

        harness.Time.Advance(TimeSpan.FromSeconds(6) - TimeSpan.FromTicks(1));
        await harness.GetAsync(id);
        Assert.Equal(1, harness.DatabaseReads);

        harness.Time.Advance(TimeSpan.FromTicks(1));
        await harness.GetAsync(id);

        Assert.Equal(2, harness.DatabaseReads);
    }

    [Theory]
    [Trait("Req", "STO-021")]
    [InlineData(-48)]
    [InlineData(48)]
    public async Task Cache_LocalWallClockJumps_DoesNotChangeTheLifetime(int hours)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished(lifetime: TimeSpan.FromMinutes(10)));
        await harness.GetAsync(id);

        harness.Time.JumpWallClock(TimeSpan.FromHours(hours));
        harness.Time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        await harness.GetAsync(id);
        Assert.Equal(1, harness.DatabaseReads);

        harness.Time.Advance(TimeSpan.FromTicks(1));
        await harness.GetAsync(id);

        Assert.Equal(2, harness.DatabaseReads);
    }

    [Fact]
    [Trait("Req", "STO-021")]
    public async Task Cache_RowGoneFromTheDatabase_IsStillServedUntilItsLifetimeEnds()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished());
        await harness.GetAsync(id);

        harness.Delete(id);

        Assert.NotNull(await harness.GetAsync(id));
    }

    [Fact]
    [Trait("Req", "STO-021")]
    public async Task Cache_ReadReturnsNoLifetime_DoesNotCacheTheTask()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished() with { ResultLifetimeRemaining = null });

        Assert.NotNull(await harness.GetAsync(id));
        Assert.NotNull(await harness.GetAsync(id));

        Assert.Equal(2, harness.DatabaseReads);
        Assert.Equal(0, harness.Log.Count(Calls.CacheHit));
    }

    [Theory]
    [Trait("Req", "STO-022")]
    [InlineData("other issuer", TaskReaderHarness.Subject)]
    [InlineData(TaskReaderHarness.Issuer, "other subject")]
    [InlineData(TaskReaderHarness.Subject, TaskReaderHarness.Issuer)]
    public async Task CacheHit_OtherOwner_ReturnsNotFound(string issuer, string subject)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Finished());
        await harness.GetAsync(id);

        Assert.Null(await harness.GetAsync(id, issuer, subject));

        // The owner is still served.
        Assert.NotNull(await harness.GetAsync(id));
    }

    [Theory]
    [Trait("Req", "STO-023")]
    [InlineData(nameof(ActiveTaskStatus.Queued))]
    [InlineData(nameof(ActiveTaskStatus.Working))]
    [InlineData(nameof(ActiveTaskStatus.InputRequired))]
    public async Task Read_ActiveTaskReadAgain_GoesToTheDatabase(string status)
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Active(Enum.Parse<ActiveTaskStatus>(status)));

        await harness.GetAsync(id);
        await harness.GetAsync(id);

        Assert.Equal(2, harness.DatabaseReads);
    }

    [Fact]
    [Trait("Req", "STO-023")]
    public async Task Read_ActiveTaskThatEnded_ReturnsTheFinishedOne()
    {
        await using var harness = new TaskReaderHarness();
        var id = harness.Store(TaskReaderHarness.Active(ActiveTaskStatus.Working));
        await harness.GetAsync(id);

        harness.Store(TaskReaderHarness.Finished(taskId: id));

        Assert.IsType<FinishedTaskSnapshot>(await harness.GetAsync(id));
    }

    private static async Task<List<Guid>> FillAsync(TaskReaderHarness harness, int count, int? resultLength)
    {
        var ids = new List<Guid>(count);
        for (var i = 0; i < count; i++)
        {
            var id = harness.Store(TaskReaderHarness.Finished(resultLength));
            await harness.GetAsync(id);
            ids.Add(id);
        }

        return ids;
    }
}
