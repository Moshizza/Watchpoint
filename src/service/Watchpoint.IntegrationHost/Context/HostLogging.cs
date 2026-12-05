using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Protobuf;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>
/// Ships the connectors' log events to the node (IHO §5.3): at most <see cref="EventsPerSecond"/> per instance and second;
/// the excess is counted and reported with the next event the instance sends.
/// </summary>
internal sealed class LogShipper(Action<HostToNode> send, int eventsPerSecond, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);

    public int EventsPerSecond { get; set; } = eventsPerSecond;

    /// <summary>Gets the events dropped so far, all instances together.</summary>
    public long Dropped { get; private set; }

    public void Ship(LogEvent logEvent)
    {
        var second = time.GetUtcNow().ToUnixTimeSeconds();
        ulong dropped;
        lock (_lock)
        {
            if (!_windows.TryGetValue(logEvent.InstanceId, out var window))
            {
                _windows[logEvent.InstanceId] = window = new Window();
            }

            if (window.Second != second)
            {
                window.Second = second;
                window.Count = 0;
            }

            if (window.Count >= EventsPerSecond)
            {
                window.Dropped++;
                Dropped++;
                return;
            }

            window.Count++;
            dropped = window.Dropped;
            window.Dropped = 0;
        }

        var batch = new LogBatch { Events = { logEvent } };
        if (dropped > 0)
        {
            batch.Dropped[logEvent.InstanceId] = dropped;
        }

        send(new HostToNode { Logs = batch });
    }

    private sealed class Window
    {
        public long Second { get; set; }

        public int Count { get; set; }

        public ulong Dropped { get; set; }
    }
}

/// <summary>
/// The loggers of one instance: category <c>Watchpoint.Connector.&lt;packageId&gt;</c>, secrets masked in the host before the
/// text leaves the process, trace level only while the protocol trace is on (spec IRT §8). The node logs them again with its scope.
/// </summary>
internal sealed class HostLoggerFactory(string instance, string package, SecretRedaction redaction, Func<bool> protocolTrace, LogShipper shipper, TimeProvider time)
    : ILoggerFactory
{
    public string Category => "Watchpoint.Connector." + package;

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("Connectors cannot add logger providers.");

    public ILogger CreateLogger(string categoryName) => new HostLogger(this);

    public void Dispose()
    {
        // Nothing to release.
    }

    private sealed class HostLogger(HostLoggerFactory owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && (logLevel > LogLevel.Trace || owner.ProtocolTrace());

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            owner.Shipper.Ship(new LogEvent
            {
                InstanceId = owner.Instance,
                TimeUs = WpValueProto.ToMicroseconds(owner.Time.GetUtcNow()),
                Level = (int)logLevel,
                EventId = eventId.Id,
                EventName = eventId.Name ?? string.Empty,
                Category = owner.Category,
                Message = owner.Redaction.Mask(formatter(state, exception)),
                Exception = exception is null ? string.Empty : owner.Redaction.Mask(exception.GetType().FullName + ": " + exception.Message),
            });
        }
    }

    private string Instance => instance;

    private SecretRedaction Redaction => redaction;

    private Func<bool> ProtocolTrace => protocolTrace;

    private LogShipper Shipper => shipper;

    private TimeProvider Time => time;
}
