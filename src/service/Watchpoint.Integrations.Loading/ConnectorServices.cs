using System.Collections.Concurrent;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Sdk.Logging;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Integration.Sdk.Polling;

namespace Watchpoint.Integrations.Loading;

/// <summary>Secret values a connection read, masked in its logs (with the declared secret field names).</summary>
public sealed class SecretRedaction(IReadOnlyCollection<string> fieldNames)
{
    private readonly ConcurrentDictionary<string, byte> _values = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> FieldNames { get; } = fieldNames;

    public void Remember(string value)
    {
        // Values of 1–3 characters would mask ordinary text; they are not credentials worth the noise.
        if (value.Length >= 4)
        {
            _values.TryAdd(value, 0);
        }
    }

    public string Mask(string text)
    {
        var masked = RedactionExtensions.MaskSecrets(text, FieldNames);
        foreach (var value in _values.Keys)
        {
            masked = masked.Replace(value, "***", StringComparison.Ordinal);
        }

        return masked;
    }
}

/// <summary>Polling loops of a connector (SDK <see cref="PollingLoop"/>), paused while the connection is not connected unless <c>RunWhenDisconnected</c>.</summary>
public sealed class ConnectorScheduler(IObservationSink sink, TimeProvider time) : IConnectorScheduler, IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<(PollingLoop Loop, bool RunWhenDisconnected)> _loops = [];
    private bool _connected;
    private bool _disposed;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _loops.Count;
            }
        }
    }

    public IDisposable SchedulePolling(string name, TimeSpan interval, Func<CancellationToken, ValueTask> work, PollingOptions? options = null)
    {
        options ??= new PollingOptions();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var loop = new PollingLoop(name, interval, work, sink, time, options);
            if (!_connected && !options.RunWhenDisconnected)
            {
                loop.Pause();
            }

            var entry = (loop, options.RunWhenDisconnected);
            _loops.Add(entry);
            return new Registration(() =>
            {
                lock (_lock)
                {
                    _loops.Remove(entry);
                }

                loop.Dispose();
            });
        }
    }

    public bool IsPaused(string name)
    {
        lock (_lock)
        {
            return _loops.First(l => l.Loop.Name == name).Loop.IsPaused;
        }
    }

    /// <summary>Pauses or resumes the loops that do not run while disconnected.</summary>
    public void SetConnected(bool connected)
    {
        lock (_lock)
        {
            _connected = connected;
            foreach (var (loop, _) in _loops.Where(l => !l.RunWhenDisconnected))
            {
                if (connected)
                {
                    loop.Resume();
                }
                else
                {
                    loop.Pause();
                }
            }
        }
    }

    public void Dispose()
    {
        List<PollingLoop> loops;
        lock (_lock)
        {
            _disposed = true;
            loops = [.. _loops.Select(l => l.Loop)];
            _loops.Clear();
        }

        loops.ForEach(l => l.Dispose());
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>HTTP clients for the connector: the SDK's TLS policies (pin, custom CA, system trust); plain HTTP only when the settings field <c>allowInsecureHttp</c> is true.</summary>
public sealed class ConnectorHttp(bool allowInsecureHttp) : ISecureHttp
{
    public bool AllowInsecureHttp { get; } = allowInsecureHttp;

    public HttpClient CreateClient(HttpClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SecureHttp.Instance.CreateClient(options with { AllowHttp = options.AllowHttp && AllowInsecureHttp });
    }
}
