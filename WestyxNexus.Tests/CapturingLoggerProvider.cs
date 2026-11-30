using System.Text;
using Microsoft.Extensions.Logging;

namespace WestyxNexus.Tests;

/// <summary>One emitted log entry, kept whole so a leak through any part of it is visible.</summary>
internal sealed record LogRecord(
    LogLevel Level, string Category, int EventId, string Message, string State, Exception? Exception);

/// <summary>
/// Collects every formatted message, its state and its exception. The raw state
/// is kept as well as the rendered message because a value can leak through
/// either.
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly List<LogRecord> _records = [];
    private readonly object _gate = new();

    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

    internal IReadOnlyList<LogRecord> Records { get { lock (_gate) return [.. _records]; } }

    /// <summary>Everything emitted, as one string - for "this value appears nowhere" assertions.</summary>
    internal string Dump()
    {
        var sb = new StringBuilder();
        foreach (var r in Records)
        {
            sb.AppendLine($"[{r.Level}] {r.Category} {r.EventId}: {r.Message}");
            sb.AppendLine($"    state: {r.State}");
            if (r.Exception is not null) sb.AppendLine($"    ex: {r.Exception}");
        }
        return sb.ToString();
    }

    public void Dispose() { }

    private void Add(LogRecord record) { lock (_gate) _records.Add(record); }

    private sealed class Sink : ILogger
    {
        private readonly CapturingLoggerProvider _owner;
        private readonly string _category;

        internal Sink(CapturingLoggerProvider owner, string category)
        {
            _owner = owner;
            _category = category;
        }

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => _owner.Add(new LogRecord(
                logLevel, _category, eventId.Id, formatter(state, exception),
                state?.ToString() ?? string.Empty, exception));
    }
}
