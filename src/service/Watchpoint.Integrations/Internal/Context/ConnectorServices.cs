using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Ids;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Integrations.Internal.Context;

/// <summary>
/// Reads the connection's secrets from the vault as the owner <c>("Integrations", connectionId)</c> with purpose
/// <c>connector</c> (spec IRT §8). Values given for a test (unsaved settings) take precedence; nothing is logged but the code.
/// </summary>
internal sealed class SecretAccessor(ConnectionId connection, IReadOnlyDictionary<string, SecretId> stored, ISecretVault vault,
    SecretRedaction redaction, ILogger logger, IReadOnlyDictionary<string, string>? plain = null) : ISecretAccessor
{
    public const string Module = "Integrations";
    public const string Purpose = "connector";

    public static SecretOwner OwnerOf(ConnectionId connection) => new(Module, connection.Value);

    public async ValueTask<ConnectorSecret?> GetAsync(string fieldId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(fieldId);
        if (plain is not null && plain.TryGetValue(fieldId, out var text))
        {
            redaction.Remember(text);
            return new ConnectorSecret(Encoding.UTF8.GetBytes(text));
        }

        if (!stored.TryGetValue(fieldId, out var id))
        {
            return null;
        }

        var read = await vault.ReadAsync(id, OwnerOf(connection), Purpose, ct).ConfigureAwait(false);
        if (!read.TryGetValue(out var value, out var error))
        {
            IntegrationLog.SecretUnavailable(logger, connection.Value, fieldId, error.Code.Value);
            return null;
        }

        using (value)
        {
            value.UseAsString(s =>
            {
                redaction.Remember(s);
                return 0;
            });
            return value.Use(bytes => new ConnectorSecret(bytes));
        }
    }
}

/// <summary>The connector instruments: meter <c>Watchpoint.Connector</c>, tags <c>connection</c> and <c>package</c>.</summary>
internal sealed partial class ConnectorMeter : IDisposable
{
    public const string MeterName = "Watchpoint.Connector";

    private readonly Meter _meter;
    private readonly Counter<long> _requests;
    private readonly Histogram<double> _duration;
    private readonly ConcurrentDictionary<(string Connection, string Package, string Name), double> _gauges = new();

    public ConnectorMeter(IMeterFactory? meterFactory = null)
    {
        _meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _requests = _meter.CreateCounter<long>("watchpoint.connector.requests");
        _duration = _meter.CreateHistogram<double>("watchpoint.connector.request.duration", "ms");
        _meter.CreateObservableGauge("watchpoint.connector.gauge", () => _gauges.Select(g =>
            new Measurement<double>(g.Value, new("connection", g.Key.Connection), new("package", g.Key.Package), new("name", g.Key.Name))));
    }

    public void CountRequest(string connection, string package, string operation, bool success, TimeSpan duration)
    {
        KeyValuePair<string, object?>[] tags = [new("connection", connection), new("package", package), new("operation", operation), new("success", success)];
        _requests.Add(1, tags);
        _duration.Record(duration.TotalMilliseconds, tags);
    }

    public void SetGauge(string connection, string package, string name, double value)
    {
        if (!GaugeName().IsMatch(name))
        {
            throw new ArgumentException($"Gauge name '{name}' does not match ^[a-z][a-z0-9_]{{1,40}}$.", nameof(name));
        }

        _gauges[(connection, package, name)] = value;
    }

    public void Remove(string connection)
    {
        foreach (var key in _gauges.Keys.Where(k => k.Connection == connection))
        {
            _gauges.TryRemove(key, out _);
        }
    }

    public void Dispose() => _meter.Dispose();

    [GeneratedRegex("^[a-z][a-z0-9_]{1,40}$")]
    private static partial Regex GaugeName();
}

/// <summary>The metrics of one connection.</summary>
internal sealed class ConnectorMetrics(ConnectorMeter meter, string connection, string package) : IConnectorMetrics
{
    public void CountRequest(string operation, bool success, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        meter.CountRequest(connection, package, operation, success, duration);
    }

    public void SetGauge(string name, double value) => meter.SetGauge(connection, package, name, value);
}

/// <summary>
/// Loggers of a connector (spec IRT §8): category <c>Watchpoint.Connector.&lt;packageId&gt;</c>, scope
/// <c>ConnectionId</c> and <c>Package</c>, secret fields and the secret values the connection read masked. While the
/// protocol trace is on, every level is enabled and also goes to the trace's buffer, whatever the node's log level.
/// </summary>
internal sealed class ConnectorLoggerFactory(ILoggerFactory inner, Guid connectionId, string package, SecretRedaction redaction,
    ProtocolTrace trace) : ILoggerFactory
{
    private Guid ConnectionId => connectionId;

    private string Package => package;

    private SecretRedaction Redaction => redaction;

    private ProtocolTrace Trace => trace;

    public string Category => "Watchpoint.Connector." + package;

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("Connectors cannot add logger providers.");

    public ILogger CreateLogger(string categoryName) => new ConnectorLogger(inner.CreateLogger(Category), this);

    public void Dispose()
    {
        // The host owns the inner factory.
    }

    private sealed class ConnectorLogger(ILogger inner, ConnectorLoggerFactory owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && (owner.Trace.IsOn || (logLevel > LogLevel.Trace && inner.IsEnabled(logLevel)));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            // The structured state may hold secret values: only the masked text is passed on.
            var text = owner.Redaction.Mask(formatter(state, exception));
            var masked = exception is null ? null : new RedactedException(owner.Redaction.Mask(exception.GetType().FullName + ": " + exception.Message));
            owner.Trace.Add(logLevel, eventId, masked is null ? text : text + Environment.NewLine + masked.Message, owner.Redaction);
            if (!inner.IsEnabled(logLevel))
            {
                return;
            }

            using (inner.BeginScope(new Dictionary<string, object?> { ["ConnectionId"] = owner.ConnectionId, ["Package"] = owner.Package }))
            {
                inner.Log(logLevel, eventId, text, masked, static (s, _) => s);
            }
        }
    }
}

/// <summary>An exception of a connector, as logged: its type and masked message only.</summary>
internal sealed class RedactedException : Exception
{
    public RedactedException(string message)
        : base(message)
    {
    }

    public RedactedException()
    {
    }

    public RedactedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
