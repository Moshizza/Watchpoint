using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Watchpoint.IntegrationHost;

/// <summary>The host's own diagnostics: one line per event on stderr, which the node's supervisor keeps (tail, IHO §6.2).</summary>
internal sealed class StderrLoggerProvider(TimeProvider time) : ILoggerProvider
{
    private static readonly Lock _write = new();

    public ILogger CreateLogger(string categoryName) => new StderrLogger(categoryName, time);

    public void Dispose()
    {
        // Nothing to release.
    }

    private sealed class StderrLogger(string category, TimeProvider time) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            var line = string.Create(CultureInfo.InvariantCulture, $"{time.GetUtcNow():O} {logLevel} {category}[{eventId.Id}] {formatter(state, exception)}");
            lock (_write)
            {
                Console.Error.WriteLine(exception is null ? line : line + " " + exception.GetType().FullName + ": " + exception.Message);
            }
        }
    }
}
