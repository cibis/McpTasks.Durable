using System.Diagnostics;
using System.Diagnostics.Metrics;
using McpTasks.Durable.Storage.Contracts;
using McpTasks.Durable.Telemetry.Contracts;
using McpTasks.Durable.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Every wait observes TestContext.Current.CancellationToken.
#pragma warning disable xUnit1069

namespace McpTasks.Durable.Tests.Telemetry;

/// <summary>The background read behind the two database gauges, on a host with a fake clock.</summary>
public sealed class DiagnosticsReaderTests
{
    private const int _timeout = 30_000;

    private const string _debt = "mcptasks.db.cleanup_debt";
    private const string _age = "mcptasks.db.oldest_xact_age";

    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _tick = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _realLimit = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<StorageDiagnostics> Result(long debt, int ageSeconds) =>
        Task.FromResult(new StorageDiagnostics(debt, TimeSpan.FromSeconds(ageSeconds)));

    private sealed class Reader : IAsyncDisposable
    {
        private readonly MeterRecorder _recorder;

        public Reader(bool withProvider = true, int registrations = 1)
        {
            Time = new FakeTimeProvider();
            Log = new CallLog(Time);
            Provider = new FakeStorageProvider(Log);
            Logs = new FakeLoggerProvider();
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace);
            builder.Services.AddSingleton<TimeProvider>(Time);
            if (withProvider)
            {
                builder.Services.AddSingleton<ITaskStorageProvider>(Provider);
            }

            for (var i = 0; i < registrations; i++)
            {
                builder.Services.AddMcpTasksTelemetry();
            }

            App = builder.Build();
            _recorder = new MeterRecorder(App.Services.GetRequiredService<IMeterFactory>());
        }

        public FakeTimeProvider Time { get; }

        public CallLog Log { get; }

        public FakeStorageProvider Provider { get; }

        public FakeLoggerProvider Logs { get; }

        public IHost App { get; }

        public int Reads => Log.Count(Calls.Diagnostics);

        public Task StartAsync() =>
            Task.Run(() => App.StartAsync(Token), Token).WaitAsync(_realLimit, Token);

        /// <summary>What the two gauges report now.</summary>
        public IReadOnlyList<Measurement> Gauges() =>
            [.. _recorder.Collect().Where(m => m.Name is _debt or _age).OrderBy(m => m.Name, StringComparer.Ordinal)];

        public double[] Values() => [.. Gauges().Select(m => m.Value)];

        public static async Task WaitForAsync(Func<bool> condition, string what)
        {
            var limit = Stopwatch.StartNew();
            while (!condition())
            {
                if (limit.Elapsed > _realLimit)
                {
                    Assert.Fail($"Timed out waiting for {what}.");
                }

                await Task.Delay(5, Token);
            }
        }

        /// <summary>Waits until the wait for the next read has begun.</summary>
        public Task WaitForTheNextWaitAsync() =>
            WaitForAsync(() => Time.HasTimerDueWithin(_interval), "the wait for the next read");

        /// <summary>Lets real time pass so that a read which is wrongly due can show itself.</summary>
        public static Task SettleAsync() => Task.Delay(100, Token);

        public async ValueTask DisposeAsync()
        {
            using var limit = new CancellationTokenSource(_realLimit);
            try
            {
                await App.StopAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                // A read the test left open does not finish.
            }

            _recorder.Dispose();
            App.Dispose();
        }
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    [Trait("Req", "TEL-007")]
    public async Task Diagnostics_AfterStart_AreReadOnceAndReportedWithTheProvider()
    {
        await using var reader = new Reader();
        reader.Provider.OnGetDiagnostics = _ => Result(17, 4);
        Assert.Equal(0, reader.Reads);

        await reader.StartAsync();
        // Without moving the clock.
        await Reader.WaitForAsync(() => reader.Values().Length == 2, "the gauges");

        Assert.Equal([17d, 4d], reader.Values());
        Assert.All(reader.Gauges(), m => Assert.Equal("fake", m.Tags["provider"]));
        await Reader.SettleAsync();
        Assert.Equal(1, reader.Reads);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    public async Task Diagnostics_RegisteredTwice_AreReadOnce()
    {
        await using var reader = new Reader(registrations: 2);

        await reader.StartAsync();
        await reader.WaitForTheNextWaitAsync();
        await Reader.SettleAsync();

        Assert.Equal(1, reader.Reads);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    public async Task Diagnostics_NextRead_Comes30SecondsAfterTheLastOneEnded()
    {
        await using var reader = new Reader();
        var first = new TaskCompletionSource<StorageDiagnostics>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        reader.Provider.OnGetDiagnostics =
            _ => Interlocked.Increment(ref reads) == 1 ? first.Task : Result(2, 2);
        await reader.StartAsync();
        await Reader.WaitForAsync(() => reader.Reads == 1, "the first read");

        // A read that takes longer than the interval is not joined by another.
        reader.Time.Advance(TimeSpan.FromSeconds(45));
        await Reader.SettleAsync();
        Assert.Equal(1, reader.Reads);
        first.SetResult(new StorageDiagnostics(1, null));
        await reader.WaitForTheNextWaitAsync();

        reader.Time.Advance(_interval - _tick);
        await Reader.SettleAsync();
        Assert.Equal(1, reader.Reads);
        reader.Time.Advance(_tick);
        await Reader.WaitForAsync(() => reader.Reads == 2, "the second read");
        await Reader.WaitForAsync(() => reader.Values() is [2d, 2d], "the new numbers");

        await reader.WaitForTheNextWaitAsync();
        reader.Time.Advance(_interval);
        await Reader.WaitForAsync(() => reader.Reads == 3, "the third read");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    public async Task Diagnostics_MetricCollection_ReadsNothing()
    {
        await using var reader = new Reader();
        await reader.StartAsync();
        await reader.WaitForTheNextWaitAsync();

        for (var i = 0; i < 50; i++)
        {
            reader.Gauges();
        }

        await Reader.SettleAsync();
        Assert.Equal(1, reader.Reads);
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostics_ReadThatDoesNotReturn_DoesNotDelayHostStart(bool blocksTheCaller)
    {
        await using var reader = new Reader();
        using var release = new ManualResetEventSlim();
        var pending = new TaskCompletionSource<StorageDiagnostics>(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.Provider.OnGetDiagnostics = _ =>
        {
            if (blocksTheCaller)
            {
                release.Wait(_realLimit * 2, CancellationToken.None);
            }

            return pending.Task;
        };

        try
        {
            await reader.StartAsync();
            await Reader.WaitForAsync(() => reader.Reads == 1, "the read");

            // Nothing is reported before a read has succeeded.
            Assert.Empty(reader.Gauges());
        }
        finally
        {
            release.Set();
            pending.TrySetResult(new StorageDiagnostics(0, null));
        }
    }

    [Theory(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostics_FailedRead_EmptiesTheGaugesWarnsAndKeepsReading(bool throwsAtOnce)
    {
        await using var reader = new Reader();
        var failure = new FakeDbException();
        var reads = 0;
        reader.Provider.OnGetDiagnostics = _ => Interlocked.Increment(ref reads) switch
        {
            1 => Result(1, 1),
            2 or 3 => throwsAtOnce ? throw failure : Task.FromException<StorageDiagnostics>(failure),
            _ => Result(4, 4),
        };
        await reader.StartAsync();
        await Reader.WaitForAsync(() => reader.Values() is [1d, 1d], "the first numbers");
        Assert.DoesNotContain(reader.Logs.Entries, e => e.Level >= LogLevel.Warning);

        for (var read = 2; read <= 3; read++)
        {
            await reader.WaitForTheNextWaitAsync();
            reader.Time.Advance(_interval);
            await Reader.WaitForAsync(() => reader.Reads == read, $"read {read}");
            await Reader.WaitForAsync(() => reader.Gauges().Count == 0, "the gauges to report nothing");
        }

        await Reader.WaitForAsync(
            () => reader.Logs.Entries.Any(e => e.Level == LogLevel.Warning), "the warning");
        Assert.DoesNotContain(reader.Logs.Entries, e => e.Level > LogLevel.Warning);
        Assert.False(
            reader.App.Services.GetRequiredService<IHostApplicationLifetime>()
                .ApplicationStopping.IsCancellationRequested);

        await reader.WaitForTheNextWaitAsync();
        reader.Time.Advance(_interval);
        await Reader.WaitForAsync(() => reader.Values() is [4d, 4d], "the numbers after the failures");
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    public async Task Diagnostics_FirstReadFails_ReportsNothingAndTheHostRuns()
    {
        await using var reader = new Reader();
        reader.Provider.OnGetDiagnostics = _ => throw new InvalidOperationException("no database");

        await reader.StartAsync();
        await Reader.WaitForAsync(
            () => reader.Logs.Entries.Any(e => e.Level == LogLevel.Warning), "the warning");
        await reader.WaitForTheNextWaitAsync();

        Assert.Empty(reader.Gauges());
        Assert.False(
            reader.App.Services.GetRequiredService<IHostApplicationLifetime>()
                .ApplicationStopping.IsCancellationRequested);
    }

    [Fact(Timeout = _timeout)]
    [Trait("Req", "TEL-011")]
    public async Task Diagnostics_HostWithoutAStorageProvider_StartsAndReportsNothing()
    {
        await using var reader = new Reader(withProvider: false);

        await reader.StartAsync();
        await Reader.SettleAsync();

        Assert.Empty(reader.Gauges());
        Assert.DoesNotContain(reader.Logs.Entries, e => e.Level >= LogLevel.Warning);
    }
}
