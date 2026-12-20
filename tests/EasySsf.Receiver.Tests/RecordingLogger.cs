using Microsoft.Extensions.Logging;

namespace EasySsf.Receiver.Tests;

/// <summary>
/// A logger for tests of what is logged: keeps the formatted messages by level.
/// </summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<string> Warnings => Messages(LogLevel.Warning);

    public IReadOnlyList<string> Messages(LogLevel level)
    {
        lock (_entries)
        {
            return _entries.Where(entry => entry.Level == level).Select(entry => entry.Message).ToList();
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return true;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries)
        {
            _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
