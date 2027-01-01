using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Sdk;

/// <summary>
/// Base class providing lifecycle and reconnection loops for connectors (INT §9).
/// </summary>
public abstract class ConnectorBase : IConnector
{
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private bool _disposed;
    private volatile bool _connected;
    private readonly Lock _aliveLock = new();
    private bool _degraded;
    private bool _lost;
    private long _aliveReported;
    private long _aliveSince;
    private TimeSpan _aliveFor;
    private ITimer? _aliveTimer;
    private bool _rootReportedLost;
    private IDeviceMap? _devices;

    /// <summary>Gets the connector context provided during initialization.</summary>
    protected IConnectorContext Context { get; private set; } = null!;

    /// <summary>Gets the logger for this connector.</summary>
    protected ILogger Logger { get; private set; } = null!;

    /// <inheritdoc />
    public virtual ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
        Logger = context.Logging.CreateLogger(GetType().FullName ?? GetType().Name);
        return ValueTask.FromResult(Result.Success());
    }

    /// <inheritdoc />
    public abstract ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct);

    /// <inheritdoc />
    public abstract ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct);

    /// <summary>Connects once to the target system. Throws on failure.</summary>
    /// <param name="ct">Cancellation token.</param>
    protected abstract ValueTask ConnectOnceAsync(CancellationToken ct);

    /// <summary>Runs the main connected loop (e.g. streaming events). Returns when the connection is lost or requested to stop.</summary>
    /// <param name="ct">Cancellation token.</param>
    protected abstract ValueTask RunConnectedAsync(CancellationToken ct);

    /// <summary>Disconnects from the system. Called upon graceful stop or connection teardown.</summary>
    /// <param name="ct">Cancellation token.</param>
    protected virtual ValueTask DisconnectAsync(CancellationToken ct) => ValueTask.CompletedTask;

    /// <summary>Invoked immediately upon establishing a connection. Calls refresh and event catch-up when implemented.</summary>
    /// <param name="ct">Cancellation token.</param>
    protected virtual async ValueTask OnConnectedAsync(CancellationToken ct)
    {
        if (this is IStateRefresh refresh)
        {
            await refresh.RefreshAsync(RefreshScope.All, ct).ConfigureAwait(false);
        }

        if (this is IEventCatchUp catchUp)
        {
            await catchUp.CatchUpAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Native id of the connection's root server, whose health the base class reports: <c>Unknown</c> (reason
    /// <c>connectionLost</c>) when the connection is lost, <c>Online</c> again once reconnected after such a loss
    /// (INT §9). It has to be a server of the inventory. Default <c>root</c>. Empty: the connection has no server that stands for the
    /// whole of it, or the connector reports it itself; the base class then reports no server health.
    /// </summary>
    protected virtual string RootServerNativeId => "root";

    /// <summary>How often a quiet connection says that it is connected, at most (INT §9).</summary>
    protected internal static TimeSpan AliveInterval { get; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Says that the connector works and the target system is there though nothing happens, so that a quiet connection is not taken for
    /// a silent connector (INT §9, IRT §7.3). Call it only with a proof, as often as there is one: an answer of the system, a finished
    /// round of polls; never from a timer that would go on when the connector hangs. It says <c>Connected</c> again at most once in
    /// <see cref="AliveInterval"/>, and nothing while the connection is not connected or is degraded.
    /// </summary>
    /// <param name="validFor">How long the proof holds: until the next one is due, for a connector that asks more rarely than once in
    /// <see cref="AliveInterval"/>. The base class goes on saying it for that long.</param>
    protected void ReportAlive(TimeSpan validFor = default)
    {
        lock (_aliveLock)
        {
            if (!_connected || _degraded)
            {
                return;
            }

            var now = Context.Time.GetTimestamp();
            if (validFor > _aliveFor - Context.Time.GetElapsedTime(_aliveSince, now))
            {
                (_aliveSince, _aliveFor) = (now, validFor);
                if (validFor > AliveInterval)
                {
                    _aliveTimer ??= Context.Time.CreateTimer(_ => StillAlive(), null, AliveInterval, AliveInterval);
                }
            }

            SayAlive(now);
        }
    }

    /// <summary>
    /// Reports that the connection works only partly. It stays so until it connects anew: <see cref="ReportAlive"/> says nothing meanwhile.
    /// Nothing is said once the connection is lost.
    /// </summary>
    /// <param name="reason">Why, for administrators.</param>
    protected void ReportDegraded(ConnectorMessage reason)
    {
        lock (_aliveLock)
        {
            if (!_lost)
            {
                _degraded = true;
                Context.Health.Report(ConnectionStatus.Degraded, reason);
            }
        }
    }

    private void StillAlive()
    {
        lock (_aliveLock)
        {
            var now = Context.Time.GetTimestamp();
            if (_connected && !_degraded && Context.Time.GetElapsedTime(_aliveSince, now) <= _aliveFor)
            {
                SayAlive(now);
            }
        }
    }

    private void SayAlive(long now)
    {
        if (Context.Time.GetElapsedTime(_aliveReported, now) >= AliveInterval)
        {
            _aliveReported = now;
            Context.Health.Report(ConnectionStatus.Connected);
        }
    }

    /// <summary>Reports the connection as connected, in one step with what is remembered of it: else a report between the two is forgotten.</summary>
    private void BeginAlive()
    {
        lock (_aliveLock)
        {
            Context.Health.Report(ConnectionStatus.Connected);
            _connected = true;
            _degraded = _lost = false;
            _aliveReported = _aliveSince = Context.Time.GetTimestamp();
            _aliveFor = TimeSpan.Zero;
        }
    }

    /// <summary>Before the loss is reported: a sign of life that comes late must not follow it.</summary>
    private void EndAlive()
    {
        lock (_aliveLock)
        {
            _connected = false;
            _lost = true;
            _aliveTimer?.Dispose();
            _aliveTimer = null;
        }
    }

    /// <summary>Calculates the delay before reconnect attempt <paramref name="attempt"/> (1, 2, 4, 8, 16, 32, max 60 s ±20% jitter).</summary>
    /// <param name="attempt">The 1-based reconnect attempt number.</param>
    /// <returns>The calculated back-off delay.</returns>
    protected internal virtual TimeSpan GetReconnectDelay(int attempt)
    {
        var clampedAttempt = Math.Max(1, attempt);
        // Exponential back-off: 1, 2, 4, 8, 16, 32, 60s
        var baseSeconds = clampedAttempt >= 7 ? 60.0 : Math.Pow(2, clampedAttempt - 1);
        if (baseSeconds > 60.0)
        {
            baseSeconds = 60.0;
        }

        // ±20% jitter
        var jitterFactor = 0.8 + (Random.Shared.NextDouble() * 0.4);
        return TimeSpan.FromSeconds(baseSeconds * jitterFactor);
    }

    /// <summary>Maps an exception encountered during connection or execution to a failure category and message.</summary>
    /// <param name="exception">The exception to map.</param>
    /// <returns>A tuple of the failure category and connector message.</returns>
    protected internal virtual (FailureCategory Category, ConnectorMessage Message) MapFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var actual = exception is AggregateException agg && agg.InnerExceptions.Count == 1
            ? agg.InnerExceptions[0]
            : exception;
        actual = actual is HttpRequestException { InnerException: AuthenticationException tls } ? tls : actual;

        return actual switch
        {
            SocketException => (FailureCategory.Unreachable, ConnectorMessage.Of("connection.unreachable", ("reason", actual.Message))),
            ServerNameException name => (FailureCategory.TlsError, ConnectorMessage.Of("connection.tls_name", ("host", name.Host))),
            AuthenticationException => (FailureCategory.TlsError, ConnectorMessage.Of("connection.tls_error", ("reason", actual.Message))),
            TimeoutException => (FailureCategory.Timeout, ConnectorMessage.Of("connection.timeout", ("reason", actual.Message))),
            OperationCanceledException => (FailureCategory.ConnectionDown, ConnectorMessage.Of("connection.canceled", ("reason", actual.Message))),
            _ => (FailureCategory.InternalError, ConnectorMessage.Of("connection.error", ("reason", actual.Message))),
        };
    }

    /// <inheritdoc />
    public ValueTask StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct, Context.Stopping);
        if (this is IStateRefresh)
        {
            _devices = Context.Devices;
            _devices.Changed += OnDevicesChanged;
        }

        _loopTask = Task.Run(() => RunLoopAsync(_loopCts.Token), CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            attempt++;
            try
            {
                Context.Health.Report(ConnectionStatus.Connecting);
                await ConnectOnceAsync(ct).ConfigureAwait(false);

                // Successfully connected
                attempt = 0;
                BeginAlive();

                // Undo the base class's own Unknown of the last loss (INT §9); the first connect leaves server health
                // to the connector, and its own reports (refresh) may refine this one.
                if (_rootReportedLost)
                {
                    _rootReportedLost = false;
                    Context.Sink.ReportServerHealth(RootServerNativeId, Connectivity.Online);
                }

                await OnConnectedAsync(ct).ConfigureAwait(false);
                await RunConnectedAsync(ct).ConfigureAwait(false);

                // Returned without being stopped: the peer closed the session (INT §9).
                if (!ct.IsCancellationRequested)
                {
                    EndAlive();
                    Context.Health.Report(ConnectionStatus.Disconnected, ConnectorMessage.Of("connection.closed"));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var (_, msg) = MapFailure(ex);
                EndAlive();
                Context.Health.Report(ConnectionStatus.Disconnected, msg);
            }
            finally
            {
                EndAlive();

                // Disconnected transition
                try
                {
                    if (RootServerNativeId is { Length: > 0 } root)
                    {
                        Context.Sink.ReportServerHealth(root, Connectivity.Unknown, reason: "connectionLost");
                        _rootReportedLost = true;
                    }
                }
                catch
                {
                    // Ignore reporting failures on teardown
                }
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            var delay = GetReconnectDelay(attempt);
            try
            {
                await Task.Delay(delay, Context.Time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Devices added to the device map while connected (import, enable) get their current state at once (INT §9,
    /// INT-C-037): the connection refreshed everything when it connected, before these devices were mapped, so
    /// without this they would stay unknown until their next change.
    /// </summary>
    private void OnDevicesChanged(object? sender, DeviceMapChangedEventArgs e)
    {
        if (!_connected || e.Added.Count == 0 || this is not IStateRefresh refresh || _loopCts is not { } cts)
        {
            return;
        }

        var token = cts.Token;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await refresh.RefreshAsync(new RefreshScope(e.Added, IncludeServers: false), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // Stopping.
                }
                catch (Exception ex)
                {
                    SdkLog.AddedDevicesRefreshFailed(Logger, ex, e.Added.Count);
                }
            },
            CancellationToken.None);
    }

    private int _stopped;

    /// <inheritdoc />
    public async ValueTask StopAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        if (_devices is not null)
        {
            _devices.Changed -= OnDevicesChanged;
        }

        if (_loopCts is not null)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        }

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping
            }
            catch (Exception)
            {
                // Background loop exceptions are swallowed during StopAsync
            }
        }

        await DisconnectAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _loopCts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
