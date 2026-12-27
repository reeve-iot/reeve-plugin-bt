using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Reeve.Adapters.Bluetooth.Tests;

internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<LogLevel> _levels = new();

    public IReadOnlyList<LogLevel> Levels => _levels.ToArray();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _levels.Enqueue(logLevel);
}
