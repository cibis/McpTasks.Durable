using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace McpTasks.Durable.Tests.Fakes;

/// <summary>One log entry.</summary>
internal sealed record LogEntry(LogLevel Level, string Message, Exception? Exception, string Category, int EventId = 0);

/// <summary>Keeps every log entry of the code under test.</summary>
internal sealed class FakeLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(_entries, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(ConcurrentQueue<LogEntry> entries, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception, category, eventId.Id));
    }
}
