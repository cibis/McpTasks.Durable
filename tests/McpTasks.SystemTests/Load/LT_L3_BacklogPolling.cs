using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using McpTasks.SystemTests.Infrastructure;
using Xunit;

namespace McpTasks.SystemTests.Load;

/// <summary>
/// LT-L3 Backlog polling: at least 10 000 queued tasks (18 000 seeded on Compose, 15 000 on Azure), clients following <c>pollInterval</c>, plus one client polling at
/// 50/s. Pass criteria: queued-task reads &lt; 500/s as the MEAN over the measured window (compliant reads plus the
/// aggressive client's accepted reads), which starts 120 s after the last creation (PRO-017); the highest 10-s mean and
/// the per-second maximum are reported, not judged; the aggressive client rate-limited.
/// </summary>
/// <remarks>
/// Reduced form (architecture §14): two instances and a measured window of <see cref="Minutes"/> minutes
/// (<c>MCPTASKS_LT_L3_MINUTES</c>). The backlog is held by giving each instance ten slots filled with tasks
/// that outlast the test, so the drain rate is tiny and the estimated wait long. The matrix does not say how
/// the backlog arrives, so the scenario runs with steady arrivals and with a burst. The measured window starts
/// <see cref="WarmUp"/> after the last creation in both; the reads before it are reported, not judged.
/// </remarks>
[Collection(SystemSuite.Name)]
[Trait("Category", "System")]
[Trait("Scenario", "LT-L3")]
public sealed class LT_L3_BacklogPolling
{
    // The criterion is Required queued tasks throughout the window. The backlog and the slots per instance come from
    // the target (ScenarioLimits). Ten slots per instance drain the queue at about 7.4 tasks/s (on Azure:
    // 0.37 per slot). The steady seeding takes backlog/50 s, then WarmUp (120 s) and the window (300 s).
    //   Compose, 18 000 and 10 slots: 18 000 - 7.4 x (360 + 120 + 300) = 12 200 >= 10 000.
    //   Azure, 15 000 (the cap) and 6 slots: 15 000 - 4.4 x (300 + 120 + 300) = 11 800, margin 1 800.
    // MaxQueuedTasks is 20 000: the backlog + the 2 x slots held tasks + 1 stays under it.
    private const int Required = 10_000;
    private const int Owners = 200;

    // Clients that follow pollInterval: one per task of the first 10 000 seeded (spread over the owners by i % Owners).
    // The tasks seeded beyond it are margin for the drain and are not polled (15 000 clients at ~30 s are ~500/s by construction).
    private const int PollingClientCount = 10_000;
    private const int AggressivePerSecond = 50;
    private const double LimitPerSecond = 5;
    private const int LimitBurst = 20;

    private static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(120);
    private static readonly int Minutes =
        int.TryParse(Environment.GetEnvironmentVariable("MCPTASKS_LT_L3_MINUTES"), CultureInfo.InvariantCulture, out var m) ? m : 5;

    /// <summary>
    /// Provider and how the backlog arrives, in new calls per second: at the envelope's 50/s (§9.3), or 0 for
    /// as fast as 32 callers can, so that the backlog's clients all start within a few seconds.
    /// </summary>
    public static TheoryData<string, int> Arrivals()
    {
        var data = new TheoryData<string, int>();
        foreach (var perSecond in new[] { 50, 0 })
        {
            data.Add("postgres", perSecond);
            data.Add("sqlserver", perSecond);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Arrivals))]
    [Trait("Req", "PRO-010")]
    [Trait("Req", "PRO-011")]
    [Trait("Req", "PRO-017")]
    [Trait("Req", "REF-011")]
    public async Task Backlog_PolledAsAdvised_ReadsStayLowAndAggressiveClientIsLimited(string provider, int arrivalsPerSecond)
    {
        SystemTarget.RequireSupported("LT-L3", provider);
        var cancellationToken = TestContext.Current.CancellationToken;
        var report = new ScenarioReport(arrivalsPerSecond == 0 ? "LT-L3-burst" : "LT-L3-steady", provider);
        var window = TimeSpan.FromMinutes(Minutes);
        // The target gives the backlog and the slots (Azure: fewer slots so that the cap of 15 000 still leaves 10 000 queued).
        var limits = SystemTarget.Current.Limits;
        var backlog = limits.BacklogSeed;
        var slots = limits.BacklogSlots;
        await using var deployment = await Deployment.CreateAsync(
            report,
            provider,
            new Dictionary<string, string>
            {
                ["Tasks__MaxConcurrentTasks"] = $"{slots}",
                // With the slots held, the estimated wait is days: admit the backlog anyway.
                ["Tasks__AdmissionMaxWait"] = "30.00:00:00",
                // Room above the backlog, so that the hard cap does not refuse its last calls.
                ["Tasks__MaxQueuedTasks"] = "20000",
            },
            null,
            cancellationToken);
        using var client = new McpClient(TimeSpan.FromSeconds(60));
        using var http = new HttpClient();
        await deployment.UpAsync(cancellationToken, "app1", "app2");
        Uri[] apps = [deployment.App1, deployment.App2];
        // The rate limit is per owner per instance (PRO-011). On a load-balanced target both addresses are one URL,
        // so a client is spread over every replica and may be accepted that many times the single-instance allowance.
        var factor = limits.RateLimitFactor(apps.Length);

        // Fill every slot, and give the instances time to see enough claims for an estimate (PRO-004).
        await client.CreateSleepTasksAsync(apps, "l3-slot", 2 * slots, 3600, cancellationToken);
        await Wait.UntilAsync(
            async () => await deployment.CountAsync(
                "select count(*) from mcptasks.active_tasks where status = 'working'", cancellationToken) == 2 * slots,
            TimeSpan.FromSeconds(30),
            "every slot is taken",
            cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);

        var polling = new PollingClients(client, apps);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pollers = polling.RunAsync(stop.Token);

        // Every client creates its task and from then on polls as the replies tell it to.
        var creation = Stopwatch.StartNew();
        var refused = new CallOutcomes();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, backlog),
            new ParallelOptions { MaxDegreeOfParallelism = limits.BacklogSeedConcurrency, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                if (arrivalsPerSecond > 0
                    && TimeSpan.FromSeconds((double)i / arrivalsPerSecond) - creation.Elapsed is var early
                    && early > TimeSpan.Zero)
                {
                    await Task.Delay(early, token);
                }

                var owner = $"l3-owner-{i % Owners}";
                var reply = await refused.SendAsync(() => client.SleepAsync(apps[i % 2], owner, 1, $"l3-{i}", token), token);
                // The matrix: 10 000 queued tasks followed by clients. The seeded rest is backlog margin nobody polls.
                if (reply?.TaskId is { } id && i < PollingClientCount)
                {
                    polling.Add(id, owner, reply.PollIntervalMs ?? 0);
                }
            });
        var creationTook = creation.Elapsed;
        var createdAt = polling.Elapsed;
        var greedy = await client.CreateSleepTasksAsync(apps, "l3-greedy", 1, 1, cancellationToken);
        report.Line($"Created the backlog in {creationTook.TotalSeconds:F1} s: {string.Join("; ", refused.Describe())}");
        await Task.Delay(WarmUp, cancellationToken);

        var secondsAtStart = creation.Elapsed.TotalSeconds;
        var queuedBefore = await deployment.QueuedCountAsync(cancellationToken);
        var limitedBefore = await RateLimitedAsync(http, apps, cancellationToken);
        var aggressive = new CallOutcomes();
        var advice = new ConcurrentBag<int>();
        var measured = Stopwatch.StartNew();
        polling.StartMeasuring(window);
        await AggressiveAsync(client, deployment.App1, greedy[0], window, aggressive, advice, cancellationToken);
        var aggressiveSpan = measured.Elapsed;
        var queuedAfter = await deployment.QueuedCountAsync(cancellationToken);
        var secondsAtEnd = creation.Elapsed.TotalSeconds;
        await stop.CancelAsync();
        await pollers;
        var limitedAfter = await RateLimitedAsync(http, apps, cancellationToken);

        report.Check(
            $"Precondition: at least {Required} queued tasks throughout the window",
            queuedBefore >= Required && queuedAfter >= Required,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{queuedBefore} queued at the start, {queuedAfter} at the end ({backlog} seeded; drain {(backlog - queuedAfter) / secondsAtEnd:F1}/s " +
                $"over {secondsAtEnd:F0} s since seeding began, {secondsAtStart:F0} s at the window start; {limits.BacklogSeedConcurrency} seeding callers; " +
                $"{slots} slots per instance). {limits.BacklogNote()}"));

        var results = polling.Results();
        report.Line($"Window: {window.TotalSeconds:F0} s after {WarmUp.TotalSeconds:F0} s of warm-up; {polling.Clients} polling clients (pollers) of {backlog} seeded tasks, {Owners} owners; the other {backlog - polling.Clients} seeded tasks are not polled.");
        foreach (var line in results.Outcomes.Describe())
        {
            report.Line("  compliant clients, " + line);
        }

        // The transient before the window: reported, not judged.
        var firstFull = (int)createdAt.TotalSeconds + 1;
        var during = Enumerable.Range(0, firstFull).Select(s => results.QueuedReadsSinceStart.GetValueOrDefault(s)).ToArray();
        var after = Enumerable.Range(firstFull, (int)WarmUp.TotalSeconds - 1)
            .Select(s => results.QueuedReadsSinceStart.GetValueOrDefault(s)).ToArray();
        var busiest = Array.IndexOf(after, after.Max());
        var lastHigh = Array.FindLastIndex(after, n => n + LimitBurst >= 500);
        report.Line($"Before the window (not judged): busiest second while the backlog was created {during.Max()}; " +
            $"busiest second of the {WarmUp.TotalSeconds:F0} s after the last creation {after.Max()} (about {busiest + 1} s after it); " +
            (lastHigh < 0
                ? $"no second reached {500 - LimitBurst}."
                : $"last second with {500 - LimitBurst} or more about {lastHigh + 1} s after it."));
        report.Line("Queued reads per second after the last creation, highest of each 10 s: " + string.Join(
            ", ", after.Chunk(10).Select((chunk, i) => $"{i * 10}-{(i * 10) + chunk.Length} s: {chunk.Max()}")));

        var intervals = results.Intervals.OrderBy(i => i.Key).ToList();
        var given = intervals.Sum(i => (long)i.Value);
        int Percentile(double share)
        {
            var seen = 0L;
            return intervals.First(i => (seen += i.Value) >= share * given).Key;
        }

        report.Line($"pollIntervalMs given for queued tasks in the window: {given} replies, {intervals.Count} different values, " +
            $"min {intervals[0].Key}, p25 {Percentile(0.25)}, median {Percentile(0.5)}, p75 {Percentile(0.75)}, " +
            $"max {intervals[^1].Key} ms; below 24000 ms: {intervals.Where(i => i.Key < 24000).Sum(i => (long)i.Value)}.");
        report.Line($"Load generator: polls sent after their due time by median {results.MedianLag:F3} s, p99 {results.P99Lag:F3} s, max {results.MaxLag:F3} s.");
        // A generator that falls behind sends the overdue polls together, so show when it did, beside the peaks.
        report.Line(results.Pauses.Count == 0
            ? "Load generator: its sending loop never paused for 0.5 s or more."
            : "Load generator: pauses of its sending loop of 0.5 s or more, as window second (negative: before the window): " +
              string.Join(", ", results.Pauses.Select(p => string.Create(
                  CultureInfo.InvariantCulture, $"{p.AtSecondOfWindow:F0} s: {p.Seconds:F1} s"))));
        var high = Enumerable.Range(0, results.QueuedReadsPerSecond.Count)
            .Where(s => results.QueuedReadsPerSecond[s] + LimitBurst >= 500)
            .ToList();
        report.Line($"Window seconds with {500 - LimitBurst} or more compliant reads: {high.Count}" +
            string.Concat(high.Take(20).Select(s =>
                string.Create(CultureInfo.InvariantCulture, $"; second {s}: {results.QueuedReadsPerSecond[s]} reads, " +
                    $"largest send lag in it {results.LargestLagPerSecond[s]:F3} s"))) + ".");
        await File.WriteAllLinesAsync(
            Path.Combine(report.Directory, "per-second.csv"),
            results.QueuedReadsPerSecond
                .Select((reads, s) => string.Create(CultureInfo.InvariantCulture, $"{s},{reads},{results.LargestLagPerSecond[s]:F3}"))
                .Prepend("window_second,compliant_queued_reads,largest_send_lag_s"),
            cancellationToken);
        report.Check(
            "Precondition: the clients were not rate limited and every poll was answered",
            results.Outcomes.Failures == 0 && results.Outcomes.Refused("rate_limited") == 0,
            $"{results.Outcomes.Refused("rate_limited")} refused, {results.Outcomes.Failures} without a reply or with an error");

        // The aggressive client reads a queued task too: its accepted polls are queued-task reads.
        var perSecond = results.QueuedReadsPerSecond.ToArray();
        var aggressiveReads = aggressive.Count(CallOutcomes.Accepted) / aggressiveSpan.TotalSeconds;
        var mean = perSecond.Average() + aggressiveReads;
        var tenSeconds = Enumerable.Range(0, perSecond.Length - 9).Max(i => perSecond.Skip(i).Take(10).Average());
        report.Check(
            $"queued-task reads < 500/s (mean over the window, which starts {WarmUp.TotalSeconds:F0} s after the last creation)",
            BacklogReadRate.Passes(mean),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{polling.Clients} pollers; mean {mean:F1}/s (compliant clients {perSecond.Average():F1}/s, aggressive client {aggressiveReads:F1}/s); " +
                $"compliant clients per second: lowest {perSecond.Min()}, highest {perSecond.Max()}, highest 10-s mean {tenSeconds:F1} (reported, not judged); " +
                $"aggressive client at most {LimitBurst} in one second (its burst)"));
        report.Check(
            "Queued tasks are advised an interval of 5-30 s (PRO-010)",
            results.Intervals.Keys.All(i => i is >= 5000 and <= 30000),
            $"{results.Intervals.Keys.Min()} to {results.Intervals.Keys.Max()} ms");

        var accepted = aggressive.Count(CallOutcomes.Accepted);
        var limited = aggressive.Refused("rate_limited");
        var allowance = factor * (LimitBurst + (LimitPerSecond * aggressiveSpan.TotalSeconds) + 1);
        report.Line("Aggressive client: " + string.Join("; ", aggressive.Describe()));
        report.Check(
            "the aggressive client rate-limited",
            limited > 0 && accepted <= allowance && aggressive.Failures == 0 && advice.All(a => a >= 1),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{aggressive.Total} polls in {aggressiveSpan.TotalSeconds:F1} s ({aggressive.Total / aggressiveSpan.TotalSeconds:F1}/s): " +
                $"{accepted} accepted (allowance {allowance:F0} = {factor} x single-instance allowance, the limit being per instance and {factor} instance(s) behind the address), {limited} refused rate_limited, retryAfterSeconds " +
                $"{(advice.IsEmpty ? 0 : advice.Min())}-{(advice.IsEmpty ? 0 : advice.Max())}; " +
                $"mcptasks.calls.rejected rate_limited +{limitedAfter - limitedBefore}"));
        report.AssertAllPassed();
    }

    private static async Task<double> RateLimitedAsync(HttpClient http, Uri[] apps, CancellationToken cancellationToken)
    {
        var total = 0.0;
        foreach (var app in apps)
        {
            total += (await Metrics.ReadAsync(http, app, cancellationToken))
                .Total("mcptasks.calls.rejected", "reason", "rate_limited");
        }

        return total;
    }

    /// <summary>One client that ignores every hint and polls one task at 50/s on one instance.</summary>
    private static async Task AggressiveAsync(
        McpClient client,
        Uri app,
        CreatedTask task,
        TimeSpan window,
        CallOutcomes outcomes,
        ConcurrentBag<int> advice,
        CancellationToken cancellationToken)
    {
        var sent = new List<Task>();
        var watch = Stopwatch.StartNew();
        var due = 0;
        while (watch.Elapsed < window)
        {
            var target = (int)(watch.Elapsed.TotalSeconds * AggressivePerSecond);
            for (; due < target; due++)
            {
                sent.Add(PollAsync());
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }

        await Task.WhenAll(sent);

        async Task PollAsync()
        {
            var reply = await outcomes.SendAsync(
                () => client.GetTaskAsync(app, task.Owner, task.Id, cancellationToken), cancellationToken);
            if (reply?.Error?.RetryAfterSeconds is { } seconds)
            {
                advice.Add(seconds);
            }
        }
    }

    private sealed record PollingResults(
        CallOutcomes Outcomes,
        IReadOnlyList<int> QueuedReadsPerSecond,
        IReadOnlyDictionary<int, int> QueuedReadsSinceStart,
        IReadOnlyDictionary<int, int> Intervals,
        double MedianLag,
        double P99Lag,
        double MaxLag,
        IReadOnlyList<double> LargestLagPerSecond,
        IReadOnlyList<(double AtSecondOfWindow, double Seconds)> Pauses);

    /// <summary>One client per task, each polling when the last reply said to.</summary>
    private sealed class PollingClients(McpClient client, Uri[] apps)
    {
        private readonly PriorityQueue<Poller, TimeSpan> _due = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly CallOutcomes _outcomes = new();
        private readonly ConcurrentDictionary<int, int> _intervals = new();
        private readonly ConcurrentDictionary<int, int> _sinceStart = new();
        private readonly ConcurrentBag<double> _lags = [];
        private int[] _perSecond = [];
        private double[] _lagPerSecond = [];
        private readonly List<(TimeSpan Until, TimeSpan Length)> _pauses = [];
        private TimeSpan _from = TimeSpan.MaxValue;
        private int _clients;

        public int Clients => _clients;

        /// <summary>The clock of <see cref="PollingResults.QueuedReadsSinceStart"/>.</summary>
        public TimeSpan Elapsed => _clock.Elapsed;

        public void Add(string taskId, string owner, int pollIntervalMs)
        {
            var poller = new Poller(taskId, owner, Interlocked.Increment(ref _clients));
            Schedule(poller, TimeSpan.FromMilliseconds(pollIntervalMs));
        }

        public void StartMeasuring(TimeSpan window)
        {
            lock (_gate)
            {
                _perSecond = new int[(int)window.TotalSeconds];
                _lagPerSecond = new double[_perSecond.Length];
                _from = _clock.Elapsed;
            }
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var sent = new List<Task>();
            var previous = _clock.Elapsed;
            while (!cancellationToken.IsCancellationRequested)
            {
                var now = _clock.Elapsed;
                if (now - previous >= TimeSpan.FromSeconds(0.5))
                {
                    _pauses.Add((now, now - previous));
                }

                previous = now;
                while (TakeDue(out var poller, out var due))
                {
                    sent.Add(PollAsync(poller, due, cancellationToken));
                }

                sent.RemoveAll(t => t.IsCompletedSuccessfully);
                await Task.Delay(TimeSpan.FromMilliseconds(5), CancellationToken.None);
            }

            try
            {
                await Task.WhenAll(sent);
            }
            catch (OperationCanceledException)
            {
                // Polls under way when the test stopped polling.
            }
        }

        public PollingResults Results()
        {
            var lags = _lags.Order().ToArray();
            return new PollingResults(
                _outcomes,
                _perSecond,
                _sinceStart,
                _intervals,
                lags[lags.Length / 2],
                lags[(int)(0.99 * (lags.Length - 1))],
                lags[^1],
                _lagPerSecond,
                [.. _pauses.Select(p => ((p.Until - _from).TotalSeconds, p.Length.TotalSeconds))]);
        }

        private bool TakeDue(out Poller poller, out TimeSpan due)
        {
            lock (_gate)
            {
                if (_due.TryPeek(out _, out due) && due <= _clock.Elapsed)
                {
                    poller = _due.Dequeue();
                    return true;
                }
            }

            poller = null!;
            return false;
        }

        private void Schedule(Poller poller, TimeSpan after)
        {
            lock (_gate)
            {
                _due.Enqueue(poller, _clock.Elapsed + after);
            }
        }

        private async Task PollAsync(Poller poller, TimeSpan due, CancellationToken cancellationToken)
        {
            var sentAt = _clock.Elapsed;
            // Only polls sent within the window count; each goes to the next instance, as behind a load balancer.
            var second = sentAt >= _from ? (int)(sentAt - _from).TotalSeconds : -1;
            var measured = second >= 0 && second < _perSecond.Length;
            var app = apps[poller.Turn++ % apps.Length];
            var outcomes = measured ? _outcomes : new CallOutcomes();
            var reply = await outcomes.SendAsync(
                () => client.GetTaskAsync(app, poller.Owner, poller.TaskId, cancellationToken), cancellationToken);
            var queued = reply is { Error: null, Status: "working", StatusMessage: "Queued" };
            if (queued)
            {
                _sinceStart.AddOrUpdate((int)sentAt.TotalSeconds, 1, (_, n) => n + 1);
            }

            if (measured)
            {
                var lag = (sentAt - due).TotalSeconds;
                _lags.Add(lag);
                lock (_gate)
                {
                    _lagPerSecond[second] = Math.Max(_lagPerSecond[second], lag);
                }

                if (queued)
                {
                    Interlocked.Increment(ref _perSecond[second]);
                    _intervals.AddOrUpdate(reply!.PollIntervalMs ?? 0, 1, (_, n) => n + 1);
                }
            }

            if (reply is { Error: null, PollIntervalMs: { } interval })
            {
                Schedule(poller, TimeSpan.FromMilliseconds(interval));
            }
            else if (reply?.Error is { RetryAfterSeconds: { } seconds })
            {
                Schedule(poller, TimeSpan.FromSeconds(seconds));
            }
            else if (reply is not { Error: null })
            {
                Schedule(poller, TimeSpan.FromSeconds(5));
            }
        }

        private sealed class Poller(string taskId, string owner, int turn)
        {
            public string TaskId { get; } = taskId;

            public string Owner { get; } = owner;

            public int Turn { get; set; } = turn;
        }
    }
}
