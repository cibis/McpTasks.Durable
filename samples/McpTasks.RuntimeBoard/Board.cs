using System.Data.Common;
using System.Text.Json;
using System.Threading.Channels;

namespace McpTasks.RuntimeBoard;

/// <summary>
/// Polls the database once a second, keeps the latest snapshot and the derived events, and hands
/// both to every browser (REF-014). One poll serves all clients. The statements are SELECTs only.
/// </summary>
internal sealed partial class Board(IBoardQueries queries, string connectionString, ILogger<Board> logger)
    : BackgroundService
{
    private const int MaxEvents = 100;
    private const int AggregateEvery = 5;
    private const int RememberSeconds = 600;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock _gate = new();
    private readonly List<Channel<string>> _clients = [];
    private readonly List<BoardEvent> _events = [];
    private readonly Dictionary<string, Known> _known = [];
    private Snapshot? _good;
    private Snapshot _current = Empty(queries.Provider, null);
    private string _currentSse = string.Empty;
    private IReadOnlyList<MinuteBucket> _perMinute = [];
    private WindowStats _stats = new(0, null, null, null, null);
    private long _seq;
    private long _eventId;
    private int _polls;

    public string SnapshotJson()
    {
        lock (_gate)
        {
            return JsonSerializer.Serialize(_current with { Events = [.. _events] }, Json);
        }
    }

    /// <summary>A reader that gets the current snapshot and history first, then every update.</summary>
    public ChannelReader<string> Subscribe()
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (_gate)
        {
            channel.Writer.TryWrite(Sse("history", JsonSerializer.Serialize(_events, Json)));
            if (_currentSse.Length > 0)
            {
                channel.Writer.TryWrite(_currentSse);
            }

            _clients.Add(channel);
        }

        return channel.Reader;
    }

    public void Unsubscribe(ChannelReader<string> reader)
    {
        lock (_gate)
        {
            _clients.RemoveAll(c => c.Reader == reader);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                var snapshot = await ReadAsync(stoppingToken);
                Publish(snapshot);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPollFailed(logger, ex.Message);
                var message = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
                Publish((_good ?? Empty(queries.Provider, null)) with
                {
                    Seq = ++_seq,
                    TakenAt = DateTimeOffset.UtcNow,
                    Error = $"{ex.GetType().Name}: {message}",
                });
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static Snapshot Empty(string provider, string? error) =>
        new(0, DateTimeOffset.UtcNow, provider, error, null, new QueueInfo(0, null), [], [], [], [],
            new WindowStats(0, null, null, null, null), null);

    private async Task<Snapshot> ReadAsync(CancellationToken ct)
    {
        await using var connection = queries.CreateConnection(connectionString);
        await connection.OpenAsync(ct);

        var instanceRows = await QueryAsync(connection, queries.Instances, ct);
        var taskRows = await QueryAsync(connection, queries.Tasks, ct);
        var queueRows = await QueryAsync(connection, queries.Queue, ct);
        var finishedRows = await QueryAsync(connection, queries.Finished, ct);

        // The 30-minute aggregates scan the finished table: every fifth poll is enough.
        if (_polls++ % AggregateEvery == 0)
        {
            var perMinute = await QueryAsync(connection, queries.PerMinute, ct);
            _perMinute = [.. perMinute.Select(r => new MinuteBucket(
                Int(r, "minutes_ago"), OutcomeOf(Str(r, "status")!, Str(r, "terminal_reason")), Int(r, "n")))];
            var s = (await QueryAsync(connection, queries.Stats, ct)).FirstOrDefault();
            if (s is not null)
            {
                _stats = new WindowStats(Int(s, "n"), Dbl(s, "avg_queued_ms"), Lng(s, "max_queued_ms"),
                    Dbl(s, "avg_run_ms"), Lng(s, "max_run_ms"));
            }
        }

        var now = DateTimeOffset.UtcNow;
        var tasks = taskRows.Select(r => new TaskRow(
            Str(r, "task_id")!, Str(r, "owner_issuer") ?? string.Empty, Str(r, "owner_subject") ?? string.Empty,
            Str(r, "status")!, Str(r, "instance_id"), Str(r, "tool_name")!, Str(r, "status_message"),
            Lng(r, "queued_age_ms") ?? 0, Lng(r, "claimed_age_ms"), Lng(r, "queue_wait_ms") ?? 0,
            Dbl(r, "expires_in_s") ?? 0, Int(r, "open_inputs"))).ToList();

        var finished = finishedRows.Select(r =>
        {
            var status = Str(r, "status")!;
            var reason = Str(r, "terminal_reason");
            return new FinishedRow(Str(r, "task_id")!, Str(r, "owner_issuer") ?? string.Empty,
                Str(r, "owner_subject") ?? string.Empty, Str(r, "instance_id"), Str(r, "tool_name")!, status, reason,
                OutcomeOf(status, reason), Str(r, "status_message"), Lng(r, "queued_ms") ?? 0, Lng(r, "run_ms"),
                Lng(r, "ended_ago_ms") ?? 0);
        }).ToList();

        var instances = TrackInstances(instanceRows, finished, now);
        var q = queueRows.FirstOrDefault();
        return new Snapshot(
            ++_seq, now, queries.Provider, null,
            instances.FirstOrDefault(i => i.Leader)?.Id,
            new QueueInfo(q is null ? 0 : Int(q, "depth"), q is null ? null : Lng(q, "oldest_ms")),
            instances, tasks, finished, _perMinute, _stats, null);
    }

    /// <summary>
    /// The instances of the table plus the board's memory of the ones it saw and lost. The reaper
    /// deletes a dead row that has no task left within seconds (CTL-035), so the table hardly ever
    /// shows state dead: an instance that turns dead or vanishes is kept here, as "gone" when its
    /// row is deleted, for ten minutes.
    /// </summary>
    private List<InstanceRow> TrackInstances(List<Dictionary<string, object?>> rows, List<FinishedRow> finished, DateTimeOffset now)
    {
        var result = new List<InstanceRow>();
        var present = new HashSet<string>();
        foreach (var r in rows)
        {
            var id = Str(r, "instance_id")!;
            present.Add(id);
            var state = Str(r, "state")!;
            var labels = ParseLabels(Str(r, "labels"));
            if (!_known.TryGetValue(id, out var k))
            {
                _known[id] = k = new Known();
            }

            k.Name = labels.TryGetValue("name", out var n) && n.Length > 0 ? n : id[..8];
            k.Labels = labels;
            k.Claims = Int(r, "claims_15m");
            k.Gone = false;
            if (state == "dead")
            {
                k.DeadReason = Str(r, "dead_reason") ?? k.DeadReason;
                k.DeadSince ??= now;
            }
            else
            {
                k.DeadReason = null;
                k.DeadSince = null;
            }

            result.Add(new InstanceRow(id, k.Name, state, Str(r, "dead_reason"), Dbl(r, "lease_in_s") ?? 0,
                k.Claims, labels, Bool(r, "is_leader"), k.DeadSince is { } d ? (now - d).TotalSeconds : null));
        }

        foreach (var (id, k) in _known.ToList())
        {
            if (present.Contains(id))
            {
                continue;
            }

            if (!k.Gone)
            {
                k.Gone = true;
                k.DeadSince ??= now;
                k.DeadReason ??= ReasonFromFinished(id, finished);
            }

            var goneFor = (now - k.DeadSince!.Value).TotalSeconds;
            if (goneFor > RememberSeconds)
            {
                _known.Remove(id);
                continue;
            }

            result.Add(new InstanceRow(id, k.Name, "gone", k.DeadReason, 0, k.Claims, k.Labels, false, goneFor));
        }

        return result;
    }

    /// <summary>The reason of a vanished instance from tasks it ran that ended in the last 120 s.</summary>
    private static string ReasonFromFinished(string instanceId, List<FinishedRow> finished)
    {
        foreach (var f in finished.Where(f => f.InstanceId == instanceId && f.EndedAgoMs <= 120_000))
        {
            switch (f.TerminalReason)
            {
                case "instance_dead": return "expired";
                case "drained": return "drained";
                case "fenced": return "fenced";
            }
        }

        return "unknown";
    }

    private sealed class Known
    {
        public string Name { get; set; } = string.Empty;

        public IReadOnlyDictionary<string, string> Labels { get; set; } = new Dictionary<string, string>();

        public int Claims { get; set; }

        public string? DeadReason { get; set; }

        public DateTimeOffset? DeadSince { get; set; }

        public bool Gone { get; set; }
    }

    private void Publish(Snapshot snapshot)
    {
        lock (_gate)
        {
            var added = snapshot.Error is null && _good is not null ? Diff(_good, snapshot) : [];
            if (snapshot.Error is null)
            {
                _good = snapshot;
            }

            _events.AddRange(added);
            if (_events.Count > MaxEvents)
            {
                _events.RemoveRange(0, _events.Count - MaxEvents);
            }

            _current = snapshot;
            _currentSse = Sse("snapshot", JsonSerializer.Serialize(snapshot, Json));
            foreach (var client in _clients)
            {
                foreach (var e in added)
                {
                    client.Writer.TryWrite(Sse("event", JsonSerializer.Serialize(e, Json)));
                }

                client.Writer.TryWrite(_currentSse);
            }
        }
    }

    /// <summary>Events from two consecutive good snapshots. A changed status message is not one.</summary>
    private List<BoardEvent> Diff(Snapshot prev, Snapshot cur)
    {
        var result = new List<BoardEvent>();
        var names = cur.Instances.ToDictionary(i => i.Id, i => i.Name);
        foreach (var i in prev.Instances)
        {
            names.TryAdd(i.Id, i.Name);
        }

        string Where(string? instanceId) =>
            instanceId is not null && names.TryGetValue(instanceId, out var n) ? n : instanceId?[..Math.Min(8, instanceId.Length)] ?? "?";

        BoardEvent Make(string kind, string text, string? taskId = null, string? instanceId = null, string? outcome = null) =>
            new(++_eventId, cur.TakenAt, kind, text, taskId, instanceId, outcome);

        var prevInstances = prev.Instances.ToDictionary(i => i.Id);
        foreach (var i in cur.Instances)
        {
            if (!prevInstances.TryGetValue(i.Id, out var before))
            {
                // A row first seen dead or gone was never seen alive: a lane, no event.
                if (i.State == "active")
                {
                    result.Add(Make("instance_appeared", $"instance {i.Name} appeared", instanceId: i.Id));
                }
            }
            else if (before.State == "active" && i.State is "dead" or "gone")
            {
                // Once per instance: dead then gone is not a second death.
                var reason = i.DeadReason ?? "unknown";
                result.Add(Make("instance_died", $"instance {i.Name} died: {reason}", instanceId: i.Id, outcome: reason));
            }
        }

        var prevTasks = prev.Tasks.ToDictionary(t => t.TaskId);
        foreach (var t in cur.Tasks.Where(t => t.InstanceId is not null))
        {
            if (!prevTasks.TryGetValue(t.TaskId, out var before) || before.InstanceId is null)
            {
                result.Add(Make("task_claimed", $"{t.Tool} {Short(t.TaskId)} claimed by {Where(t.InstanceId)}",
                    t.TaskId, t.InstanceId));
            }
        }

        var seen = prev.Finished.Select(f => f.TaskId).ToHashSet();
        foreach (var f in cur.Finished.Where(f => !seen.Contains(f.TaskId)).OrderByDescending(f => f.EndedAgoMs))
        {
            result.Add(Make("task_ended", $"{f.Tool} {Short(f.TaskId)} ended: {f.Outcome}" +
                (f.InstanceId is null ? string.Empty : $" on {Where(f.InstanceId)}"), f.TaskId, f.InstanceId, f.Outcome));
        }

        return result;
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;

    private static string OutcomeOf(string status, string? reason) =>
        string.IsNullOrEmpty(reason) ? status : reason;

    private static string Sse(string name, string data) => $"event: {name}\ndata: {data}\n\n";

    private static Dictionary<string, string> ParseLabels(string? json)
    {
        var result = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    result[p.Name] = p.Value.ToString();
                }
            }
        }
        catch (JsonException)
        {
            result["labels"] = json.Length > 200 ? json[..200] : json;
        }

        return result;
    }

    private static async Task<List<Dictionary<string, object?>>> QueryAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 5;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i, ct) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    private static string? Str(Dictionary<string, object?> r, string c) => r.GetValueOrDefault(c)?.ToString();

    private static long? Lng(Dictionary<string, object?> r, string c) =>
        r.GetValueOrDefault(c) is { } v ? Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static double? Dbl(Dictionary<string, object?> r, string c) =>
        r.GetValueOrDefault(c) is { } v ? Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static int Int(Dictionary<string, object?> r, string c) => (int)(Lng(r, c) ?? 0);

    private static bool Bool(Dictionary<string, object?> r, string c) =>
        r.GetValueOrDefault(c) is { } v && Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture) != 0;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Poll failed, retrying: {Reason}")]
    private static partial void LogPollFailed(ILogger logger, string reason);
}
