using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace McpTasks.Conformance;

/// <summary>
/// Failure diagnostics only: keeps the events of the SqlClient event sources in bounded rings, so a
/// failed test can show where a connection was opened, routed or retried. The main source and the
/// (much noisier) SNI sources have a ring each, and everything around the first crash cut is pinned.
/// It never throws into SqlClient and does no blocking work in the event callback.
/// </summary>
internal sealed partial class SqlClientTrace : EventListener
{
    private const string MainSource = "Microsoft.Data.SqlClient.EventSource";
    private const int MainCapacity = 3000;
    private const int SniCapacity = 1500;
    private const int PinnedCapacity = 1500;
    private const int PayloadLimit = 300;
    private const int SniMinimumPayload = 12;
    private static readonly TimeSpan Before = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan After = TimeSpan.FromSeconds(10);

    private static readonly string[] SourceNames =
    [
        MainSource,
        "Microsoft.Data.SqlClient.SNI",
        "Microsoft.Data.SqlClient.ManagedSNI",
    ];

    private readonly object _gate = new();
    private readonly Queue<Entry> _main = new();
    private readonly Queue<Entry> _sni = new();
    private readonly List<Entry> _pinned = [];
    private readonly List<string> _enabled = [];
    private DateTime? _cutAt;

    /// <summary>One recorded event.</summary>
    internal readonly record struct Entry(DateTime Time, string Text);

    /// <summary>The names of the event sources that were found and enabled.</summary>
    public string EnabledSources
    {
        get
        {
            lock (_gate)
            {
                return _enabled.Count == 0 ? "(none found)" : string.Join(", ", _enabled);
            }
        }
    }

    /// <summary>Called when the first crash cut happens: pins the last seconds and the next ones.</summary>
    public void MarkCut()
    {
        lock (_gate)
        {
            if (_cutAt is not null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            _cutAt = now;

            // At most the last 500 of the 3 s before, so that the 10 s after the cut keep room.
            var earlier = _main.Concat(_sni).Where(e => e.Time >= now - Before).OrderBy(e => e.Time).ToList();
            foreach (var entry in earlier.Skip(Math.Max(0, earlier.Count - 500)))
            {
                Pin(entry);
            }
        }
    }

    /// <summary>Forgets the cut and everything recorded, for the next test.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _cutAt = null;
            _pinned.Clear();
            _main.Clear();
            _sni.Clear();
        }
    }

    /// <summary>The pinned entries, the first <paramref name="max"/> of them.</summary>
    public IReadOnlyList<Entry> Pinned(int max)
    {
        lock (_gate)
        {
            return [.. _pinned.Take(max)];
        }
    }

    /// <summary>The entries of one ring (main or SNI), the last <paramref name="max"/> of them.</summary>
    public IReadOnlyList<Entry> Ring(bool sni, int max)
    {
        lock (_gate)
        {
            var ring = sni ? _sni : _main;
            return [.. ring.Skip(Math.Max(0, ring.Count - max))];
        }
    }

    /// <summary>The entries of both rings whose text satisfies the predicate, the last <paramref name="max"/>, by time.</summary>
    public IReadOnlyList<Entry> Matching(Func<string, bool> predicate, int max)
    {
        lock (_gate)
        {
            var list = _main.Concat(_sni).Where(entry => predicate(entry.Text)).OrderBy(entry => entry.Time).ToList();
            return list.Count <= max ? list : list.GetRange(list.Count - max, max);
        }
    }

    /// <summary>Formats an entry as one line.</summary>
    public static string Format(Entry entry) =>
        string.Create(CultureInfo.InvariantCulture, $"  {entry.Time:HH:mm:ss.fff}Z {entry.Text}");

    /// <inheritdoc />
    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        try
        {
            if (Array.IndexOf(SourceNames, eventSource.Name) >= 0)
            {
                EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
                lock (_gate)
                {
                    _enabled.Add(eventSource.Name);
                }
            }
        }
        catch (Exception)
        {
            // Diagnostics must never disturb SqlClient.
        }
    }

    /// <inheritdoc />
    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        try
        {
            var isMain = eventData.EventSource.Name == MainSource;
            var payload = new StringBuilder();
            if (eventData.Message is { Length: > 0 } message && eventData.Payload is { Count: > 0 } values)
            {
                try
                {
                    payload.Append(string.Format(CultureInfo.InvariantCulture, message, [.. values]));
                }
                catch (FormatException)
                {
                    payload.Append(message);
                }
            }
            else if (eventData.Payload is { Count: > 0 } items)
            {
                payload.Append(string.Join(", ", items.Select(item => Convert.ToString(item, CultureInfo.InvariantCulture))));
            }
            else
            {
                payload.Append(eventData.Message);
            }

            var cleaned = Secret().Replace(payload.ToString().ReplaceLineEndings(" "), "$1=***");
            if (!isMain && cleaned.Length < SniMinimumPayload)
            {
                return;
            }

            if (cleaned.Length > PayloadLimit)
            {
                cleaned = cleaned[..PayloadLimit] + "...";
            }

            var text = string.Create(
                CultureInfo.InvariantCulture,
                $"[{eventData.EventSource.Name.Replace("Microsoft.Data.SqlClient.", string.Empty, StringComparison.Ordinal)}] {eventData.EventName}/{eventData.EventId} t{eventData.OSThreadId} {cleaned}");
            var entry = new Entry(eventData.TimeStamp.ToUniversalTime(), text);
            lock (_gate)
            {
                var ring = isMain ? _main : _sni;
                ring.Enqueue(entry);
                while (ring.Count > (isMain ? MainCapacity : SniCapacity))
                {
                    ring.Dequeue();
                }

                if (_cutAt is { } cut && entry.Time <= cut + After)
                {
                    Pin(entry);
                }
            }
        }
        catch (Exception)
        {
            // Diagnostics must never disturb SqlClient.
        }
    }

    // Called under the lock.
    private void Pin(Entry entry)
    {
        if (_pinned.Count < PinnedCapacity)
        {
            _pinned.Add(entry);
        }
    }

    [GeneratedRegex(@"(?i)\b(password|pwd)\s*=\s*[^;,\s]*")]
    private static partial Regex Secret();
}
