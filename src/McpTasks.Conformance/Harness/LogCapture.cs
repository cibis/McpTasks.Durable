using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace McpTasks.Conformance.Harness;

/// <summary>Keeps the latest warnings and errors of a host, to explain a failure.</summary>
internal sealed class LogCapture : ILoggerProvider
{
    private const int Capacity = 200;

    // Information of the control plane (heartbeat, reaper, instance loop, leader) has a ring of its own, so
    // that it never pushes a warning out; it is printed with the log, which only a failed test prints.
    private const int ControlPlaneCapacity = 400;
    private const string ControlPlaneCategory = "McpTasks.Durable.ControlPlane";

    private readonly ConcurrentQueue<string> _entries = new();
    private readonly ConcurrentQueue<string> _controlPlane = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    public override string ToString() =>
        string.Join(Environment.NewLine, _entries)
        + (_controlPlane.IsEmpty
            ? string.Empty
            : Environment.NewLine + "Control plane, Information and above:" + Environment.NewLine
                + string.Join(Environment.NewLine, _controlPlane));

    private static void Add(ConcurrentQueue<string> queue, int capacity, string entry)
    {
        queue.Enqueue(entry);
        while (queue.Count > capacity)
        {
            queue.TryDequeue(out _);
        }
    }

    private sealed class Logger(LogCapture capture, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        private readonly bool _controlPlane = category.Contains(ControlPlaneCategory, StringComparison.Ordinal);

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel is >= LogLevel.Warning and not LogLevel.None
            || (_controlPlane && logLevel is LogLevel.Information);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var entry = $"{DateTime.UtcNow:HH:mm:ss.fff} {logLevel} {category}: {formatter(state, exception)} {exception}";
            if (logLevel >= LogLevel.Warning)
            {
                Add(capture._entries, Capacity, entry);
            }

            if (_controlPlane)
            {
                Add(capture._controlPlane, ControlPlaneCapacity, entry);
            }
        }
    }
}
