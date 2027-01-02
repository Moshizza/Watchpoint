using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Loading;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;
using IConnectionStore = Watchpoint.Integration.Abstractions.Context.IConnectionStore;
using KernelMessage = Watchpoint.Kernel.Text.Message;

namespace Watchpoint.Integrations.Internal.Connections;

/// <summary>What a connection runtime needs from the node.</summary>
internal sealed class ConnectionRuntimeServices
{
    /// <summary>Gets or sets what stores that a version on trial connected (IRT §11).</summary>
    public Func<ConnectionId, Task> TrialConnected { get; set; } = _ => Task.CompletedTask;

    /// <summary>Gets or sets what notes that a connector could not read its event cursor (IRT §11).</summary>
    public Func<ConnectionId, Task> CursorGap { get; set; } = _ => Task.CompletedTask;

    public required IConnectionHost Host { get; init; }

    public required IPackageCatalog Packages { get; init; }

    public required ConnectorContextFactory Contexts { get; init; }

    public required Storage.IConnectionStoreRepository StoreRepository { get; init; }

    public required InventoryCoordinator Inventory { get; init; }

    public required ConnectionStateRecorder Recorder { get; init; }

    public required IRegistryReader Registry { get; init; }

    public required ConnectionsOptions Options { get; init; }

    public required TimeProvider Time { get; init; }

    public required ILogger Logger { get; init; }

    /// <summary>A number in [0, 1) for the restart jitter.</summary>
    public Func<double> Random { get; init; } = System.Random.Shared.NextDouble;
}

/// <summary>
/// The state machine of one connection (spec IRT §7.2). Every operation, connector report and timer is a message
/// processed one at a time by the connection's mailbox; the mailbox never awaits connector code, which runs on its own
/// tasks bounded by the runtime's timeouts (a connector that hangs or ignores cancellation is abandoned, ADR-003).
/// Transitions are recorded in order on a separate queue (<see cref="ConnectionStateRecorder"/>), so slow I/O never
/// delays the state machine of this or any other connection.
/// </summary>
internal sealed class ConnectionRuntime : IAsyncDisposable
{
    /// <summary>Within this time a second abandonment gives an isolated connection a process of its own.</summary>
    internal static readonly TimeSpan OwnProcessWindow = TimeSpan.FromHours(1);

    /// <summary>How long an instance ended by force may take before the connection says so.</summary>
    internal static readonly TimeSpan EndingPatience = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _sinkDrain = TimeSpan.FromSeconds(5);

    /// <summary>How long the commands under way may take when the connection goes to another node: well within the limit of the handover (spec CLU §10).</summary>
    internal static readonly TimeSpan HandoverDrain = TimeSpan.FromSeconds(5);

    private readonly ConnectionRuntimeServices _services;
    private readonly ConnectionsOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly object _sender;
    private readonly Channel<Action> _mailbox = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _loop;
    private readonly SerialQueue _records;
    private readonly ConnectionStore _store;
    private readonly SemaphoreSlim _inventoryGate = new(1, 1);
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private readonly List<TaskCompletionSource> _stopWaiters = [];

    // Mailbox state: read and written by the mailbox only.
    private Connection _connection;
    private ConnectionState _state;
    private KernelMessage? _reason;
    private Instance? _instance;
    private Instance? _tearingDown;
    private Task _teardown = Task.CompletedTask;
    private DateTimeOffset? _lastAbandonment;
    private string? _abandonedSettings;
    private KernelMessage? _note;
    private bool _ownProcess;
    private int _generation;
    private bool _activated;
    private bool _blocked;
    private bool _restartRequested;
    private bool _deleting;
    private bool _packageAvailable = true;
    private string? _waitsFor;
    private bool _owned = true;
    private bool _shutdown;
    private bool _following;
    private KernelMessage? _stopReason;
    private ITimer? _restartTimer;
    private int _restartToken;
    private DateTimeOffset _restartDue;
    private bool _startForHostReturn;
    private int _hostReturnStarts;
    private DateTimeOffset _lastHostReturnStart;
    private ITimer? _failoverTimer;
    private int _backoffAttempt;
    private ITimer? _faultAfterTimer;
    private int _faultAfterToken;
    private bool _describedOnce;
    private DateTimeOffset _lastDescribe;
    private bool _flooding;
    private bool _rootsUnavailable;
    private bool _held;
    private bool _upgrading;
    private bool _canary;
    private bool _trialFaulted;
    private bool _trialHealthy;
    private long _hostRestartUntil;
    private TaskCompletionSource _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Read from any thread.
    private volatile bool _waitsForHost;
    private ConnectionStatus _status;
    private ConnectionInventory? _inventory;
    private Instance? _running;
    private int _restartCount;
    private long _lastConnectedTicks;

    public ConnectionRuntime(Connection connection, ConnectionRuntimeServices services, object sender)
    {
        _connection = connection;
        _services = services;
        _options = services.Options;
        _time = services.Time;
        _logger = services.Logger;
        _sender = sender;
        _state = connection.Enabled ? ConnectionState.Configured : ConnectionState.Disabled;
        _status = new ConnectionStatus(connection.Id, _state, null, _time.GetUtcNow(), 0, null, ConnectionCounters.Zero);
        _records = new SerialQueue(_logger, connection.Id.Value);
        _store = new ConnectionStore(connection.Id, services.StoreRepository, _logger);
        Trace = new ProtocolTrace(_time);
        Trace.Set(connection.ProtocolTraceUntil);
        _loop = Task.Run(RunMailboxAsync);
    }

    public Connection Connection => Volatile.Read(ref _connection);

    public ConnectionCounterSource Counters { get; } = new();

    /// <summary>Gets the protocol trace of the connection: kept across its instances (spec IRT §8).</summary>
    public ProtocolTrace Trace { get; }

    private DateTimeOffset? LastConnected => Interlocked.Read(ref _lastConnectedTicks) is var ticks and > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    public ConnectionStatus Status
    {
        get
        {
            var status = Volatile.Read(ref _status);
            return status with
            {
                RestartCount = Volatile.Read(ref _restartCount),
                LastConnectedAt = LastConnected,
                Counters = Counters.Snapshot(),
                Inventory = Volatile.Read(ref _inventory),
                Losses = Counters.Losses,
                Flooding = Volatile.Read(ref _flooding),
                Silent = status.State == ConnectionState.Connected && Running is { } instance && SilentFor(instance) is not null,
            };
        }
    }

    /// <summary>Gets the instance that accepts commands and inventory calls (state <c>Connected</c> or <c>Degraded</c>), if any.</summary>
    internal Instance? Running => Volatile.Read(ref _running);

    /// <summary>Gets the current instance, whatever its state (tests, watchdog).</summary>
    internal Instance? Current { get; private set; }

    // ---- Package upgrade (IRT §11); the manager drives it ----

    /// <summary>Gets a task that completes at the next transition, or when the running instance's first inventory is in.</summary>
    internal Task Moved => Volatile.Read(ref _moved).Task;

    /// <summary>Gets a value indicating whether the running instance connected and its inventory was reconciled.</summary>
    internal bool Described => Running is { Described: true };

    /// <summary>Gets a value indicating whether the version on trial faulted since it was resumed, even if it restarted since.</summary>
    internal bool TrialFaulted => Volatile.Read(ref _trialFaulted);

    /// <summary>
    /// Gets a value indicating whether the version on trial was connected with its inventory reconciled since it was
    /// resumed: a drop right after counts as a lost connection, however soon the upgrade looks.
    /// </summary>
    internal bool TrialHealthy => Volatile.Read(ref _trialHealthy);

    /// <summary>Gets a value indicating whether the host may be restarting for another connection (IHO §9): a version on trial is not judged.</summary>
    internal bool HostRestartExpected => _time.GetUtcNow().UtcTicks < Interlocked.Read(ref _hostRestartUntil);

    private void OnHostRestartExpected(TimeSpan within)
    {
        Interlocked.Exchange(ref _hostRestartUntil, within > TimeSpan.Zero ? (_time.GetUtcNow() + within).UtcTicks : 0);
        // What was up before the restart says nothing about the instance after it.
        Volatile.Write(ref _trialHealthy, false);
        Signal();
    }

    /// <summary>Before activation: an upgrade is under way; <paramref name="held"/> keeps the connector down until it is taken up.</summary>
    internal void InitializeUpgrade(bool held)
    {
        _upgrading = true;
        _held = held;
        _status = _status with { Upgrading = true };
    }

    /// <summary>Marks the start and the end of an upgrade, for clients and commands.</summary>
    public Task SetUpgradingAsync(bool upgrading) => Invoke(() =>
    {
        if (_upgrading != upgrading)
        {
            _upgrading = upgrading;
            _canary &= upgrading;
            Publish(_state, _reason);
        }
    });

    /// <summary>
    /// Stops the connector and keeps it down. With <paramref name="drain"/>, it takes no new call but the commands in flight end
    /// first (each by its deadline). <see langword="false"/> when an instance did not stop by itself in time: an in-process one
    /// is left behind, muted; an isolated one has by then been ended by force (§7.3). Either way the upgrade does not go on.
    /// </summary>
    public async Task<bool> SuspendAsync(bool drain)
    {
        var (stopped, instance) = await InvokeAsync(() =>
        {
            _held = true;
            _canary = false;
            _stopReason = KernelMessage.Of("irt.connection.upgrading");
            CancelRestartTimer();
            var leaving = _instance ?? _tearingDown;
            if (_instance is not null)
            {
                _instance.Drain = drain;
            }

            Converge();
            return (WhenStopped(), leaving);
        }).ConfigureAwait(false);
        await stopped.ConfigureAwait(false);
        return instance is not { LeftRunning: true };
    }

    /// <summary>Lets the connector run again with <paramref name="connection"/>; as a canary it neither imports nor orphans.</summary>
    public Task ResumeAsync(Connection connection, bool canary) => Invoke(() =>
    {
        _connection = connection;
        _held = false;
        _canary = canary;
        _trialFaulted = false;
        _trialHealthy = false;
        _blocked = false;
        _describedOnce = false;
        _backoffAttempt = 0;
        CancelRestartTimer();
        Converge();
    });

    /// <summary>The version on trial is kept: what it sees now imports and orphans as usual.</summary>
    public Task EndTrialAsync() => Invoke(() =>
    {
        _canary = false;
        if (Running is { } instance)
        {
            TriggerReconcile(instance, null);
        }
    });

    // ---- Operations (each completes once the mailbox processed it) ----

    /// <summary>The runtime may run connectors (start-up phase <c>Connections</c>).</summary>
    public Task ActivateAsync() => Invoke(() =>
    {
        _activated = true;
        Volatile.Write(ref _shutdown, false);
        Converge();
    });

    public Task StartAsync() => Invoke(() =>
    {
        _connection = _connection with { Enabled = true };
        _blocked = false;
        CancelRestartTimer();
        Converge();
    });

    /// <summary>Disables the connection; completes when its connector is stopped (or abandoned).</summary>
    public async Task StopAsync(KernelMessage? reason = null)
    {
        var stopped = await InvokeAsync(() =>
        {
            _connection = _connection with { Enabled = false };
            _stopReason = reason;
            Converge();
            return WhenStopped();
        }).ConfigureAwait(false);
        await stopped.ConfigureAwait(false);
    }

    /// <summary>Restarts the connector with a new instance; completes when the restart began.</summary>
    public Task RestartAsync() => Invoke(() =>
    {
        _blocked = false;
        CancelRestartTimer();
        if (_instance is not null)
        {
            _restartRequested = true;
            _stopReason = KernelMessage.Of("irt.connection.restart");
        }

        Converge();
    });

    /// <summary>Takes a new configuration; with <paramref name="restart"/>, a running connector restarts with it.</summary>
    public Task ReconfigureAsync(Connection connection, bool restart) => Invoke(() =>
    {
        _connection = connection;
        ApplyTrace();
        if (restart)
        {
            _blocked = false;
            _describedOnce = false;
            CancelRestartTimer();
            if (_instance is not null)
            {
                _restartRequested = true;
                _stopReason = KernelMessage.Of("irt.connection.settingsChanged");
            }
        }

        Converge();
    });

    /// <summary>
    /// Takes the row another node wrote (spec IRT §7.6): a running connector stops when it is disabled and restarts when its
    /// settings, secrets or host changed. Returns at once, without waiting for a stop.
    /// </summary>
    public Task FollowAsync(Connection connection) => Invoke(() => Following(() =>
    {
        var before = _connection;
        _connection = connection;
        ApplyTrace();
        var restart = !JsonElement.DeepEquals(before.Settings, connection.Settings) || before.HostMode != connection.HostMode || before.HostId != connection.HostId
            || before.Secrets.Count != connection.Secrets.Count || before.Secrets.Except(connection.Secrets).Any();
        if (restart || (connection.Enabled && !before.Enabled))
        {
            _blocked = false;
            CancelRestartTimer();
        }

        if (!connection.Enabled)
        {
            _stopReason = null;
        }
        else if (restart)
        {
            _describedOnce = false;
            if (_instance is not null)
            {
                _restartRequested = true;
                _stopReason = KernelMessage.Of("irt.connection.settingsChanged");
            }
        }

        Converge();
    }));

    /// <summary>Runs a change made on another node: a node that does not own the connection keeps its transitions to itself.</summary>
    private void Following(Action change)
    {
        _following = true;
        try
        {
            change();
        }
        finally
        {
            _following = false;
        }
    }

    /// <summary>
    /// The trace takes effect on the running instance at once: in this process through <see cref="Trace"/>, in a host process
    /// through the instance's proxy. An instance being launched takes it over itself (<see cref="LaunchAsync"/>).
    /// </summary>
    private void ApplyTrace()
    {
        Trace.Set(_connection.ProtocolTraceUntil);
        if (_instance is not { } instance)
        {
            return;
        }

        lock (instance)
        {
            (instance.Hosted?.Connector as IHostedInstance)?.SetProtocolTrace(Trace.Until);
        }
    }

    /// <summary>The package version of the connection became unavailable (disabled, removed) or available again.</summary>
    public async Task SetPackageAvailableAsync(bool available, string reason, string? code = null)
    {
        var stopped = await InvokeAsync(() =>
        {
            _packageAvailable = available;
            var waitsFor = available ? null : reason + code;
            var changed = waitsFor != _waitsFor;
            _waitsFor = waitsFor;
            _stopReason = available ? null : PackageReason(reason, code);
            if (!available)
            {
                CancelRestartTimer();
            }

            Converge();

            // Why it waits may change while it does.
            if (changed && !available && _state == ConnectionState.Configured)
            {
                Transition(_state, _stopReason);
            }

            return WhenStopped();
        }).ConfigureAwait(false);
        if (!available)
        {
            await stopped.ConfigureAwait(false);
        }
    }

    /// <summary>Whether the connection waits for its package version.</summary>
    public bool AwaitsPackage => !Volatile.Read(ref _packageAvailable);

    private static KernelMessage PackageReason(string reason, string? code) =>
        code is null ? KernelMessage.Of("irt.connection." + reason) : KernelMessage.Of("irt.connection." + reason, ("code", code));

    /// <summary>Sets whether this node owns the connection before it is activated (cluster, spec CLU §6).</summary>
    /// <param name="owned">Whether the connection is owned.</param>
    internal void InitializeOwned(bool owned) => _owned = owned;

    /// <summary>
    /// The connection's lease was gained (the connector starts: resync, catch-up) or lost (the connector stops; completes
    /// when it is stopped) in a cluster (spec CLU §6).
    /// </summary>
    /// <param name="owned">Whether this node owns the connection now.</param>
    /// <param name="handover">Whether a lost one is handed over: the commands under way may end first, for <see cref="HandoverDrain"/> at most.</param>
    /// <returns>A task that completes when the change is applied (on loss: when the connector stopped).</returns>
    public async Task SetOwnedAsync(bool owned, bool handover = false)
    {
        var stopped = await InvokeAsync(() =>
        {
            _owned = owned;
            _stopReason = owned ? null : KernelMessage.Of("irt.connection.notOwned");
            if (!owned)
            {
                CancelRestartTimer();
            }

            if (handover && _instance is not null)
            {
                _instance.DrainLimit = HandoverDrain;
                _instance.Drain = true;
            }

            Converge();
            return WhenStopped();
        }).ConfigureAwait(false);
        if (!owned)
        {
            await stopped.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the connector for a node shutdown (the connection stays enabled). The commands under way may end first, for <see cref="HandoverDrain"/> at most.
    /// </summary>
    public async Task ShutdownAsync()
    {
        var stopped = await InvokeAsync(() =>
        {
            _activated = false;
            Volatile.Write(ref _shutdown, true);
            _stopReason = KernelMessage.Of("irt.connection.shutdown");
            CancelRestartTimer();
            if (_instance is not null)
            {
                _instance.DrainLimit = HandoverDrain;
                _instance.Drain = true;
            }

            Converge();
            return WhenStopped();
        }).ConfigureAwait(false);
        await stopped.ConfigureAwait(false);
        await _records.DrainAsync().ConfigureAwait(false);
    }

    /// <summary>Stops the connector before the connection is deleted.</summary>
    /// <param name="byOtherNode">Whether another node deleted the connection (spec IRT §7.6).</param>
    public async Task DeleteAsync(bool byOtherNode = false)
    {
        var stopped = await InvokeAsync(() =>
        {
            _deleting = true;
            _status = _status with { Deleting = true };
            _connection = _connection with { Enabled = false };
            _stopReason = KernelMessage.Of("irt.connection.deleted");
            CancelRestartTimer();
            if (byOtherNode)
            {
                Following(Converge);
            }
            else
            {
                Converge();
            }

            return WhenStopped();
        }).ConfigureAwait(false);
        await stopped.ConfigureAwait(false);

        // The stop does not wait for a part of an import that is being written (REG §8), but what it creates has to go too.
        await _inventoryGate.WaitAsync().ConfigureAwait(false);
        _inventoryGate.Release();
        await _records.DrainAsync().ConfigureAwait(false);
    }

    /// <summary>The connection was not deleted after all: it is <paramref name="connection"/> again and runs as before.</summary>
    public Task KeepAsync(Connection connection) => Invoke(() =>
    {
        _deleting = false;
        _status = _status with { Deleting = false };
        _connection = connection;
        _blocked = false;
        _stopReason = null;
        Converge();
    });

    /// <summary>The ingest's flooding signal for this connection (fast, thread-safe).</summary>
    public void OnFlooding(bool flooding, int pending) => Post("flooding", () =>
    {
        IntegrationLog.Flooding(_logger, _connection.Id.Value, flooding, pending);
        Volatile.Write(ref _flooding, flooding);
        var sink = _instance?.Services?.Sink;
        if (sink is not null)
        {
            sink.Flooding = flooding;
        }

        Transition(_state, flooding ? KernelMessage.Of("irt.connection.flooding", ("pending", pending)) : _instance is null ? _reason : null);
        var id = _connection.Id;
        _records.Post(() => _services.Recorder.ReportRootHealthAsync(id, native => new HealthReport(sink?.LastServerHealth(native)?.Connectivity ?? Connectivity.Online,
            flooding ? [ObservationSink.FloodingFault] : [], flooding ? "irt.connection.flooding" : null)));
    });

    /// <summary>The registry changed: rebuilds the device map of the running instance.</summary>
    public void RefreshDeviceMap() => Post("device map", () =>
    {
        if (_instance is { Services: not null } instance)
        {
            RebuildMap(instance);
        }
    });

    /// <summary>A host changed (it went away, a backup connected): the connection fails over when that is due (IHO §9).</summary>
    public void CheckFailover() => Post("failover", FailOverWhenDue);

    /// <summary>Gets whether the connection waits for a restart because its last start found its host unavailable.</summary>
    internal bool WaitsForHost => _waitsForHost;

    /// <summary>Its host is connected: a connection waiting for it starts after <paramref name="delay"/> (IHO §9).</summary>
    public void StartOnHostReturn(TimeSpan delay) => Post("host return", () => HostReturned(delay));

    /// <summary>The periodic watchdog check (spec IRT §7.3): hung commands, silence, describe interval.</summary>
    public void Check() => Post("watchdog", () =>
    {
        Trace.Expire();
        if (_instance is not { } instance)
        {
            return;
        }

        var now = _time.GetUtcNow();
        if (instance.Commands.FirstOrDefault(c => now > c.Value + _options.HungCommandGrace) is { Key: var hung } && hung != Guid.Empty)
        {
            IntegrationLog.HungCommand(_logger, _connection.Id.Value, hung);
            _restartRequested = true;
            _stopReason = KernelMessage.Of("irt.connection.hungCommand", ("command", hung.ToString("D")));
            Converge();
            return;
        }

        if (_state == ConnectionState.Connected)
        {
            var silence = SilentFor(instance);
            if (silence is { } silent && !instance.SilenceWarned)
            {
                IntegrationLog.SilentConnector(_logger, _connection.Id.Value, silent);
            }

            instance.SilenceWarned = silence is not null;
        }

        if (_state is ConnectionState.Connected or ConnectionState.Degraded && _describedOnce && now - _lastDescribe >= _connection.DescribeInterval)
        {
            TriggerReconcile(instance, null);
        }

        if (_state is ConnectionState.Connected or ConnectionState.Degraded && instance.RefreshDue <= now && instance.Hosted is { } hosted)
        {
            instance.RefreshDue = null;
            Track(RefreshAsync(instance, hosted.Connector));
        }
    });

    /// <summary>How long nothing came from the connector, once that is longer than its limit (spec IRT §7.3); read from any thread.</summary>
    private TimeSpan? SilentFor(Instance instance)
    {
        if (instance.Services is not { } services)
        {
            return null;
        }

        var silence = _time.GetElapsedTime(Math.Max(Interlocked.Read(ref instance.LastActivity), services.Sink.LastReport));
        return silence >= (instance.Hosted?.Limits?.SilenceTimeout ?? _options.SilenceTimeout) ? silence : null;
    }

    // ---- Calls on the running connector ----

    /// <summary>Describes the inventory now and reconciles it (manual rediscovery).</summary>
    public async Task<Result<ReconciliationResult>> DescribeAndReconcileAsync(CancellationToken ct)
    {
        if (Running is not { } instance)
        {
            return IntegrationErrors.NotRunning(_connection.Id, ConnectionColumns.StateText(Status.State));
        }

        // Who asked may leave: what the registry has only a part of is brought to its end.
        var reconcile = ReconcileWithRetryAsync(instance, null);
        _ = Track(reconcile);
        return await reconcile.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Calls the running connector, bounded by <paramref name="timeout"/>; an exception or a hang is a connector fault.</summary>
    public async Task<Result<T>> CallAsync<T>(string operation, Func<IConnector, CancellationToken, Task<T>> call, TimeSpan timeout, CancellationToken ct)
    {
        if (Running is not { Hosted: { } hosted } instance)
        {
            return IntegrationErrors.NotRunning(_connection.Id, ConnectionColumns.StateText(Status.State));
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, instance.Stopping.Token);
        try
        {
            return await ConnectorCall.RunAsync(() => call(hosted.Connector, linked.Token), timeout, _time).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return IntegrationErrors.NotRunning(_connection.Id, ConnectionColumns.StateText(ConnectionState.Stopping));
        }
        catch (Exception ex)
        {
            Fault(instance, ex, operation);
            return Error.Internal(operation + " failed: " + HostingErrors.ExceptionTypeOf(ex));
        }
    }

    /// <summary>Executes a command (spec IRT §7.5): cancelled at its deadline, counted, a connector exception faults the connection.</summary>
    public async ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectorCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        var started = _time.GetTimestamp();
        var result = await ExecuteCoreAsync(command, ct).ConfigureAwait(false);
        Counters.CountCommand(result.Outcome == CommandOutcome.Succeeded, _time.GetElapsedTime(started));
        return result;
    }

    public async ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(IReadOnlyList<ConnectorCommand> commands, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Count == 0)
        {
            return [];
        }

        if (Running is not { Hosted: { } batchHosted } instance || !ConnectorFeatures.Has<IBatchCommandExecutor>(batchHosted.Connector, out var batch) || !TryResolveAll(instance, commands, out var resolved))
        {
            var results = new List<ConnectorCommandResult>(commands.Count);
            foreach (var command in commands)
            {
                results.Add(await ExecuteAsync(command, ct).ConfigureAwait(false));
            }

            return results;
        }

        var started = _time.GetTimestamp();
        var deadline = commands.Min(c => c.Deadline);
        List<DeviceKey> devices = [.. resolved.Select(c => c.Target.Key)];
        instance.Services!.Sink.OnCommand(devices);
        var outcome = await GuardedAsync(instance, commands.Select(c => c.CommandId).ToList(), deadline,
            token => batch.ExecuteBatchAsync(resolved, token).AsTask(), ct).ConfigureAwait(false);
        instance.Services!.Sink.OnCommand(devices);
        IReadOnlyList<ConnectorCommandResult> all = outcome.Results ?? [.. commands.Select(_ => outcome.Failure!)];
        foreach (var result in all)
        {
            Counters.CountCommand(result.Outcome == CommandOutcome.Succeeded, _time.GetElapsedTime(started));
        }

        return all;
    }

    public bool SupportsBatch => ConnectorFeatures.Has<IBatchCommandExecutor>(Running?.Hosted?.Connector);

    /// <summary>Completes when the transitions so far are recorded (StatusChanged raised, timeline row, WP_SYS record).</summary>
    internal async Task RecordedAsync()
    {
        await Invoke(() => { }).ConfigureAwait(false);
        await _records.DrainAsync().ConfigureAwait(false);
    }

    /// <summary>Gets a value indicating whether work off the mailbox is under way: a start, a stop, an inventory (tests: their clock stands still until it ended).</summary>
    internal bool Working => _background.Keys.Any(t => !t.IsCompleted);

    public async ValueTask DisposeAsync()
    {
        _mailbox.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
        await Task.WhenAll(_background.Keys).ConfigureAwait(false);
        await _teardown.ConfigureAwait(false);
        await _records.DisposeAsync().ConfigureAwait(false);
        _restartTimer?.Dispose();
        _failoverTimer?.Dispose();
        _faultAfterTimer?.Dispose();
        _store.Dispose();
        _inventoryGate.Dispose();
    }

    // ---- Mailbox ----

    private Task Invoke(Action action) => InvokeAsync(() =>
    {
        action();
        return Task.CompletedTask;
    }).Unwrap();

    private Task<T> InvokeAsync<T>(Func<T> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_mailbox.Writer.TryWrite(() =>
        {
            try
            {
                done.TrySetResult(action());
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
                throw;
            }
        }))
        {
            done.TrySetException(new ObjectDisposedException(nameof(ConnectionRuntime)));
        }

        return done.Task;
    }

    private void Post(string operation, Action action) =>
        _mailbox.Writer.TryWrite(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                IntegrationLog.RuntimeOperationFailed(_logger, ex, _connection.Id.Value, operation);
            }
        });

    private async Task RunMailboxAsync()
    {
        await foreach (var action in _mailbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                IntegrationLog.RuntimeOperationFailed(_logger, ex, _connection.Id.Value, "operation");
            }
        }
    }

    // ---- State machine (mailbox only) ----

    private void Converge()
    {
        if (_state == ConnectionState.Stopping)
        {
            return;
        }

        if (_instance is not null)
        {
            if (!_connection.Enabled || _restartRequested || _deleting || !_packageAvailable || !_activated || !_owned || _held)
            {
                BeginTeardown(stopping: true);
            }

            return;
        }

        if (_tearingDown is not null)
        {
            return;
        }

        if (_connection.Enabled && _activated && _owned && !_blocked && _packageAvailable && !_deleting && !_held && _restartTimer is null)
        {
            BeginStart();
            return;
        }

        var target = _connection.Enabled && !_deleting ? ConnectionState.Configured : ConnectionState.Disabled;
        if (_state != ConnectionState.Faulted || target == ConnectionState.Disabled || !_packageAvailable || !_activated || !_owned)
        {
            if (_state != target)
            {
                CancelRestartTimer();
                Transition(target, _stopReason);
            }
        }

        CompleteStopWaiters();
    }

    private void BeginStart()
    {
        var instance = new Instance(++_generation, _connection) { Trial = _canary };
        ForgetAbandonmentsOfOtherSettings(_connection);
        instance.OwnProcess = _ownProcess;
        _instance = instance;
        Current = instance;
        _stopReason = null;
        Transition(ConnectionState.Starting, null);
        var previous = _teardown;
        instance.Launch = Track(LaunchAsync(instance, previous));
    }

    private void BeginTeardown(bool stopping)
    {
        var instance = _instance!;
        if (!stopping)
        {
            NoteTrialFault();
        }

        _instance = null;
        Volatile.Write(ref _running, null);
        CancelFaultAfter();
        _tearingDown = instance;
        if (stopping)
        {
            Transition(ConnectionState.Stopping, _stopReason);
        }

        _teardown = Track(TeardownAsync(instance));
    }

    /// <summary>
    /// Notes that the version on trial faulted: before its instance is let go, or whoever judges the trial could take it for a lost
    /// connection. Kept, as the restart after a back-off may be faster than the judgement. Not while the host restarts for another connection.
    /// </summary>
    private void NoteTrialFault()
    {
        if (_canary && !HostRestartExpected)
        {
            Volatile.Write(ref _trialFaulted, true);
        }
    }

    private void OnTornDown(Instance instance)
    {
        if (ReferenceEquals(_tearingDown, instance))
        {
            _tearingDown = null;
        }

        if (_state == ConnectionState.Stopping)
        {
            _restartRequested = false;
            Transition(_connection.Enabled && !_deleting ? ConnectionState.Configured : ConnectionState.Disabled, _stopReason);
        }

        // A stop is done when the teardown it caused is done, even if a later start runs the connection again.
        if (_tearingDown is null)
        {
            _stopWaiters.ForEach(w => w.TrySetResult());
            _stopWaiters.Clear();
        }

        Converge();
    }

    private void OnHealth(Instance instance, ConnectorStatus status, ConnectorMessage? reason)
    {
        if (!ReferenceEquals(instance, _instance))
        {
            return;
        }

        // Without a reason of its own, a connection that was abandoned before says so.
        var message = reason?.ToMessage(_connection.PackageId.Value) ?? _note;
        var services = instance.Services!;
        switch (status)
        {
            case ConnectorStatus.Connected or ConnectorStatus.Degraded:
                {
                    var next = status == ConnectorStatus.Connected ? ConnectionState.Connected : ConnectionState.Degraded;
                    if (_state == next && message == _reason)
                    {
                        return;
                    }

                    var firstConnect = _state is ConnectionState.Starting or ConnectionState.Reconnecting or ConnectionState.Faulted;
                    CancelFaultAfter();
                    _backoffAttempt = 0;
                    _hostReturnStarts = 0;
                    Interlocked.Exchange(ref _lastConnectedTicks, _time.GetUtcNow().UtcTicks);

                    // Resume the polling loops and accept calls before the state is published, as the disconnect path stops
                    // both before it: whoever sees Connected also sees polling running (IRT-U-053 failed on the reverse
                    // order) and can call the connector (IRT-U-093: a reconciliation was refused as "not running").
                    services.Scheduler.SetConnected(true);
                    Volatile.Write(ref _running, instance);
                    Transition(next, _flooding ? _reason : message);

                    // Symmetric to MarkRootServersUnknownAsync (ConnectionStateRecorder, on Faulted/Stopping/Disabled,
                    // which sets _rootsUnavailable above): without this, a connector that never reports its own
                    // per-server health (e.g. the simulator) would leave every root server's last recorded
                    // connectivity at Unknown forever once a connection has been down once, so
                    // IsServerChainUnavailable (STA §6.1) would never reclassify its devices as available again.
                    // Gated on _rootsUnavailable (not just "any connect") so the very first connect of a connection
                    // that was never marked unavailable does not report a redundant health observation.
                    if (_rootsUnavailable)
                    {
                        _rootsUnavailable = false;
                        var id = _connection.Id;
                        var connectivity = status == ConnectorStatus.Connected ? Connectivity.Online : Connectivity.Degraded;
                        var back = status == ConnectorStatus.Connected ? "irt.connection.connected" : "irt.connection.degraded";
                        _records.Post(() => _services.Recorder.ReportRootHealthAsync(id, native => services.Sink.LastServerHealth(native) is { } last
                            ? last with { Reason = back } : new HealthReport(connectivity, [], back)));
                    }

                    if (firstConnect)
                    {
                        OnConnected(instance);
                    }

                    break;
                }

            default:
                if (_state is ConnectionState.Connected or ConnectionState.Degraded
                    || (_state == ConnectionState.Starting && status == ConnectorStatus.Disconnected))
                {
                    Volatile.Write(ref _running, null);
                    services.Scheduler.SetConnected(false);
                    Transition(ConnectionState.Reconnecting, message);
                    StartFaultAfter(instance);
                }

                // The connector says itself what it loses (INT §9), but not through a cut link: the values shown are old from now on.
                if (!_rootsUnavailable && instance.Hosted?.Connector is IHostedInstance { IsHostUnreachable: true })
                {
                    _rootsUnavailable = true;
                    var connection = _connection.Id;

                    // A server that is offline stays offline and a fault stays: a short cut must not end their alarms and raise them anew.
                    _records.Post(() => _services.Recorder.ReportRootHealthAsync(connection, native => services.Sink.LastServerHealth(native) is { } last
                        ? last.Connectivity == Connectivity.Offline ? null : last with { Connectivity = Connectivity.Unknown, Reason = message?.Key }
                        : new HealthReport(Connectivity.Unknown, [], message?.Key)));
                }

                break;
        }
    }

    /// <summary>
    /// The instance's host is in a crash loop (IHO §6.2): Faulted with the host's reason. The instance stays; it initializes
    /// itself again in the host once the host is back, and its Connected report ends the fault. With <paramref name="relaunch"/>
    /// (a remote host unavailable past the failover delay, IHO §9) the instance is disposed and the connection starts again at
    /// once, so the host placement picks its backup host.
    /// </summary>
    private void OnHostFaulted(Instance instance, string code, bool relaunch = false)
    {
        if (!ReferenceEquals(instance, _instance) || _state is ConnectionState.Stopping or ConnectionState.Disabled)
        {
            return;
        }

        NoteTrialFault();
        Volatile.Write(ref _running, null);
        instance.Services?.Scheduler.SetConnected(false);
        CancelFaultAfter();
        if (relaunch)
        {
            BeginTeardown(stopping: false);
            ScheduleRestart(TimeSpan.Zero);
        }

        Transition(ConnectionState.Faulted, KernelMessage.Of(code));
    }

    private void OnConnected(Instance instance)
    {
        if (!_describedOnce || _time.GetUtcNow() - _lastDescribe >= _connection.DescribeInterval)
        {
            TriggerReconcile(instance, null);
        }

        // ConnectorBase refreshes and catches up by itself (INT §9).
        if (instance.Hosted?.Connector is { } connector && !ConnectorFeatures.IsConnectorBase(connector)
            && (ConnectorFeatures.Has<IStateRefresh>(connector) || ConnectorFeatures.Has<IEventCatchUp>(connector)))
        {
            instance.RefreshDue = null;
            Track(RefreshAsync(instance, connector));
        }
    }

    private void OnLaunchRefused(Instance instance, Error error)
    {
        if (!ReferenceEquals(instance, _instance))
        {
            return;
        }

        IntegrationLog.ConnectorInitializeRefused(_logger, _connection.Id.Value, error.Code.Value);
        _blocked = true;
        BeginTeardown(stopping: false);
        Transition(ConnectionState.Faulted, KernelMessage.Of("irt.connection.initializeRefused", ("code", error.Code.Value)));
    }

    private void OnPackageAbsent(Instance instance, PackageAbsence absence)
    {
        if (!ReferenceEquals(instance, _instance))
        {
            return;
        }

        _packageAvailable = false;
        _waitsFor = absence.Reason + absence.Code;
        _stopReason = PackageReason(absence.Reason, absence.Code);
        BeginTeardown(stopping: false);
        Transition(ConnectionState.Configured, _stopReason);
    }

    /// <summary>A connector call threw or hung (L4): Faulted, the instance is disposed and a restart is scheduled with back-off.</summary>
    private void Fault(Instance instance, Exception exception, string operation) => Post("fault", () =>
    {
        // A host that went away during a call is no fault of its connector: the instance says so itself (hostRestarted, hostUnreachable) and goes on in
        // the host when that is back. One that did not start yet is started again.
        if (!ReferenceEquals(instance, _instance) || (operation != "start" && HostingErrors.IsHostUnavailable(exception)))
        {
            return;
        }

        IntegrationLog.ConnectorFaulted(_logger, _connection.Id.Value, operation + ": " + exception.GetType().FullName + ": " + exception.Message);
        BeginTeardown(stopping: false);
        var attempt = ++_backoffAttempt;
        var delay = Backoff(attempt);
        ScheduleRestart(delay);
        _waitsForHost = HostingErrors.IsHostUnavailable(exception);
        IntegrationLog.RestartScheduled(_logger, _connection.Id.Value, delay, attempt);
        Transition(ConnectionState.Faulted, KernelMessage.Of("irt.connection.faulted", ("operation", operation), ("exception", HostingErrors.ExceptionTypeOf(exception))));
        FailOverWhenDue();

        // The host may be back already: it connected while this start was failing.
        if (_services.Host.ReadyHost(_connection) is not null)
        {
            HostReturned(TimeSpan.Zero);
        }
    });

    private void ScheduleRestart(TimeSpan delay)
    {
        _waitsForHost = false;
        _startForHostReturn = false;
        var token = ++_restartToken;
        _restartDue = _time.GetUtcNow() + delay;
        _restartTimer?.Dispose();
        _restartTimer = _time.CreateTimer(_ => Post("restart timer", () => OnRestartTimer(token)), null, delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Brings the restart of a connection that waits for its host forward (IHO §9). The back-off is kept for a later failure of
    /// its own. Until the connection connects, each such start comes later after the previous one (1, 2, 4… s), so that a host
    /// that connects and drops again and again causes no storm of starts.
    /// </summary>
    private void HostReturned(TimeSpan stagger)
    {
        if (!_waitsForHost || _restartTimer is null)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var delay = stagger;
        if (_hostReturnStarts > 0 && _lastHostReturnStart + Backoff(_hostReturnStarts) - now is var spacing && spacing > delay)
        {
            delay = spacing;
        }

        if (now + delay >= _restartDue)
        {
            return;
        }

        if (delay > TimeSpan.Zero)
        {
            ScheduleRestart(delay);
            _startForHostReturn = true;
            return;
        }

        CancelRestartTimer();
        CountHostReturnStart();
        Interlocked.Increment(ref _restartCount);
        Converge();
    }

    private void CountHostReturnStart()
    {
        _hostReturnStarts++;
        _lastHostReturnStart = _time.GetUtcNow();
    }

    internal TimeSpan Backoff(int attempt)
    {
        var max = _options.MaxRestartBackoff;
        var initial = _options.InitialRestartBackoff;
        var factor = Math.Pow(2, Math.Min(attempt - 1, 30));
        var delay = TimeSpan.FromTicks((long)Math.Min(initial.Ticks * factor, max.Ticks));
        var jitter = 1 + (((_services.Random() * 2) - 1) * _options.RestartJitter);
        return TimeSpan.FromTicks((long)Math.Min(delay.Ticks * jitter, max.Ticks));
    }

    private void OnRestartTimer(int token)
    {
        if (token != _restartToken || _restartTimer is null)
        {
            return;
        }

        _restartTimer.Dispose();
        _restartTimer = null;
        _waitsForHost = false;
        if (_startForHostReturn)
        {
            CountHostReturnStart();
        }

        Interlocked.Increment(ref _restartCount);
        Converge();
    }

    /// <summary>
    /// Starts the connection again when its failover to a backup host is due (IHO §9), without waiting for the back-off: now, or
    /// by a timer that asks again when it fires, as the host may be back by then. An instance being started is left to succeed or
    /// fail (<see cref="Fault"/> asks again).
    /// </summary>
    private void FailOverWhenDue()
    {
        _failoverTimer?.Dispose();
        _failoverTimer = null;
        if (!_connection.Enabled || _deleting || _state is ConnectionState.Stopping or ConnectionState.Disabled or ConnectionState.Starting
            || _services.Host.FailoverDue(_connection) is not { } due)
        {
            return;
        }

        if (due > TimeSpan.Zero)
        {
            _failoverTimer = _time.CreateTimer(_ => CheckFailover(), null, due, Timeout.InfiniteTimeSpan);
        }
        else if (_instance is { } instance)
        {
            OnHostFaulted(instance, HostingErrors.HostUnavailable, relaunch: true);
        }
        else if (_restartTimer is not null)
        {
            CancelRestartTimer();
            Interlocked.Increment(ref _restartCount);
            Converge();
        }
    }

    private void CancelRestartTimer()
    {
        _waitsForHost = false;
        _restartToken++;
        _restartTimer?.Dispose();
        _restartTimer = null;
    }

    private void StartFaultAfter(Instance instance)
    {
        CancelFaultAfter();
        var token = _faultAfterToken;
        _faultAfterTimer = _time.CreateTimer(_ => Post("fault after", () =>
        {
            if (token == _faultAfterToken && ReferenceEquals(instance, _instance) && _state == ConnectionState.Reconnecting)
            {
                // Display only: the connector keeps trying (spec IRT §7.2).
                Transition(ConnectionState.Faulted, KernelMessage.Of("irt.connection.reconnectTimeout"));
            }
        }), null, _options.FaultAfter, Timeout.InfiniteTimeSpan);
    }

    private void CancelFaultAfter()
    {
        _faultAfterToken++;
        _faultAfterTimer?.Dispose();
        _faultAfterTimer = null;
    }

    private void Transition(ConnectionState next, KernelMessage? reason)
    {
        if (next == _state && Equals(reason, _reason))
        {
            return;
        }

        Publish(next, reason);
    }

    private void Publish(ConnectionState next, KernelMessage? reason)
    {
        if (next == ConnectionState.Faulted)
        {
            NoteTrialFault();
        }

        var previous = _state;
        _state = next;
        _reason = reason;
        if (next is ConnectionState.Faulted or ConnectionState.Stopping or ConnectionState.Disabled)
        {
            _rootsUnavailable = true;
        }
        var status = new ConnectionStatus(_connection.Id, next, reason, _time.GetUtcNow(), Volatile.Read(ref _restartCount),
            LastConnected, ConnectionCounters.Zero)
        {
            Upgrading = _upgrading,
            Deleting = _deleting,
        };
        Volatile.Write(ref _status, status);
        var transition = new ConnectionTransition(_connection, previous, status with { Counters = Counters.Snapshot() }, Recorded: _owned || !_following);
        _records.Post(() => _services.Recorder.RecordAsync(transition, _sender));
        Signal();
    }

    private void Signal()
    {
        if (Described && _status.State == ConnectionState.Connected && !HostRestartExpected)
        {
            Volatile.Write(ref _trialHealthy, true);
        }

        Interlocked.Exchange(ref _moved, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private Task WhenStopped()
    {
        if (_instance is null && _tearingDown is null && _state != ConnectionState.Stopping)
        {
            return Task.CompletedTask;
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopWaiters.Add(done);
        return done.Task;
    }

    private void CompleteStopWaiters()
    {
        if (_instance is null && _tearingDown is null && _state != ConnectionState.Stopping)
        {
            _stopWaiters.ForEach(w => w.TrySetResult());
            _stopWaiters.Clear();
        }
    }

    // ---- Background work (never on the mailbox) ----

    private Task Track(Task task)
    {
        _background.TryAdd(task, 0);
        _ = task.ContinueWith(t =>
        {
            _background.TryRemove(t, out _);
            if (t.IsFaulted)
            {
                // No fire-and-forget without a trace: every background failure is logged.
                IntegrationLog.RuntimeOperationFailed(_logger, t.Exception!.GetBaseException(), _connection.Id.Value, "background work");
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task LaunchAsync(Instance instance, Task previous)
    {
        await previous.ConfigureAwait(false);
        var ct = instance.Stopping.Token;
        var connection = instance.Connection;
        try
        {
            // Another node may have named a version this one does not have yet: it waits, it is not refused.
            if (_services.Packages.WhyNotActive(connection.PackageId, connection.PackageVersion) is { } absence)
            {
                Post("launch", () => OnPackageAbsent(instance, absence));
                return;
            }

            if (!_services.Packages.GetSettingsSchema(connection.PackageId, connection.PackageVersion, connection.ServerType).TryGetValue(out var schema, out var error)
                || !(await ConnectorCall.RunAsync(() => Task.FromResult(_services.Host.Create(connection, instance.OwnProcess)), _options.InitializeTimeout, _time).ConfigureAwait(false))
                    .TryGetValue(out var hosted, out error))
            {
                Post("launch", () => OnLaunchRefused(instance, error!));
                return;
            }

            lock (instance)
            {
                if (instance.Abandoned)
                {
                    // The teardown gave up waiting for this launch: nobody else releases the instance.
                    _ = Track(DisposeLateAsync(hosted));
                    return;
                }

                instance.Hosted = hosted;
                if (hosted.Connector is IHostedInstance hostedInstance)
                {
                    hostedInstance.HostFaulted += (_, e) => Post("host faulted", () => OnHostFaulted(instance, e.Code, e.Relaunch));
                    hostedInstance.HostRestartExpected += (_, e) => Post("host restart", () => OnHostRestartExpected(e.Within));
                    hostedInstance.PredecessorChecked += (_, e) => Post("predecessor", () => OnPredecessor(instance.Connection, e.MayRun));
                    hostedInstance.SetProtocolTrace(Trace.Until);
                }

                IConnectionStore store = instance.Trial ? new TrialStore(_store, instance, () => _services.TrialConnected(connection.Id)) : _store;
                instance.Services = _services.Contexts.Create(connection, schema, hosted, store, Counters,
                    (status, reason) =>
                    {
                        if (instance.Services?.End.Refuses() == true)
                        {
                            return;
                        }

                        Interlocked.Exchange(ref instance.LastActivity, _time.GetTimestamp());
                        // Noted here, on the connector's call: what it does next (its catch-up) already counts as connected.
                        if (status == ConnectorStatus.Connected)
                        {
                            instance.ReportedConnected = true;
                        }

                        if (reason?.Key == CursorGapReason)
                        {
                            _ = Track(_services.CursorGap(connection.Id));
                        }

                        Post("health", () => OnHealth(instance, status, reason));
                    },
                    snapshot => Track(ReconcileWithRetryAsync(instance, snapshot)),
                    ct, trace: Trace);
                instance.InitializeCalled = true;
            }

            var initialized = await ConnectorCall.RunAsync(() =>
            {
                var call = hosted.Connector.InitializeAsync(instance.Services.Context, ct).AsTask();
                instance.Call = call;
                return call;
            }, _options.InitializeTimeout, _time).ConfigureAwait(false);
            if (!initialized.IsSuccess)
            {
                Post("launch", () => OnLaunchRefused(instance, initialized.Error));
                return;
            }

            try
            {
                await ConnectorCall.RunAsync(async () =>
                {
                    var call = hosted.Connector.StartAsync(ct).AsTask();
                    instance.Call = call;
                    await call.ConfigureAwait(false);
                    return true;
                }, _options.StartTimeout, _time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                IntegrationLog.HungStart(_logger, connection.Id.Value, _options.StartTimeout);
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped while starting.
        }
        catch (Exception ex)
        {
            Fault(instance, ex, "start");
        }
    }

    private async Task TeardownAsync(Instance instance)
    {
        try
        {
            if (instance.Drain)
            {
                await DrainAsync(instance).ConfigureAwait(false);
            }

            await instance.Stopping.CancelAsync().ConfigureAwait(false);
            var abandoned = false;
            try
            {
                await instance.Launch.WaitAsync(_options.StopTimeout, _time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                abandoned = true;
            }

            HostedConnector? hosted;
            InstanceServices? services;
            bool initialized;
            lock (instance)
            {
                instance.Abandoned = abandoned;
                hosted = instance.Hosted;
                services = instance.Services;
                initialized = instance.InitializeCalled;
            }

            if (!abandoned && hosted is not null && initialized)
            {
                abandoned = !await BoundedAsync(token => hosted.Connector.StopAsync(token).AsTask(), "stop").ConfigureAwait(false);
            }

            if (!abandoned && hosted is not null)
            {
                abandoned = !await BoundedAsync(_ => hosted.Connector.DisposeAsync().AsTask(), "dispose").ConfigureAwait(false);
            }

            instance.LeftRunning = abandoned;
            if (abandoned)
            {
                IntegrationLog.ConnectorAbandoned(_logger, instance.Connection.Id.Value);
            }

            services?.End.End();

            // Out of process the instance is ended for certain: also one whose StartAsync or InitializeAsync never returned, though
            // it then answered Stop and Dispose. The successor starts only after this (OnTornDown).
            if (hosted?.Connector is IHostedInstance isolated && instance.Connection.HostMode != HostMode.InProcess
                && (abandoned || !await HasReturnedAsync(instance.Call).ConfigureAwait(false)))
            {
                var gone = await EndedAsync(isolated).ConfigureAwait(false);
                Post("abandoned", () => OnAbandoned(instance.Connection, gone));
            }

            if (services is not null)
            {
                await services.ReleaseAsync(_sinkDrain).ConfigureAwait(false);
            }

            // Released even when abandoned: an in-process instance that hangs keeps its load context alive by itself.
            hosted?.Release?.Dispose();
        }
        catch (Exception ex)
        {
            IntegrationLog.RuntimeOperationFailed(_logger, ex, instance.Connection.Id.Value, "teardown");
        }
        finally
        {
            Post("torn down", () => OnTornDown(instance));
        }
    }

    /// <summary>Waits for the commands in flight, each to its deadline at most, and all to the limit of the instance.</summary>
    private async Task DrainAsync(Instance instance)
    {
        var limit = instance.DrainLimit is { } within ? _time.GetUtcNow() + within : DateTimeOffset.MaxValue;
        while (!instance.Commands.IsEmpty)
        {
            var last = instance.Commands.Values.Max();
            var until = (last < limit ? last : limit) - _time.GetUtcNow();
            if (until <= TimeSpan.Zero)
            {
                return;
            }

            var ended = instance.CommandEnded;
            if (instance.Commands.IsEmpty)
            {
                return;
            }

            await Task.WhenAny(ended, Task.Delay(until, _time)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends an instance by force and waits for it however long it takes: the successor must not start before. A process the
    /// system cannot end would leave the connection silent, so after <see cref="EndingPatience"/> the connection says it.
    /// </summary>
    private async Task<bool> EndedAsync(IHostedInstance instance)
    {
        var ending = instance.AbandonAsync();
        try
        {
            return await ending.WaitAsync(EndingPatience, _time).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!ending.IsCompleted)
        {
            IntegrationLog.InstanceStillEnding(_logger, _connection.Id.Value, EndingPatience);
        }

        KernelMessage? before = null;
        var stillEnding = KernelMessage.Of("irt.connection.oldInstanceStillEnding");
        Post("still ending", () =>
        {
            before = _reason;
            Transition(_state, stillEnding);
        });
        var gone = await ending.ConfigureAwait(false);
        Post("ended", () =>
        {
            if (ReferenceEquals(_reason, stillEnding))
            {
                Transition(_state, before);
            }
        });
        return gone;
    }

    private async Task<bool> HasReturnedAsync(Task call)
    {
        if (!call.IsCompleted)
        {
            try
            {
                await call.WaitAsync(_options.StopTimeout, _time).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!call.IsCompleted)
            {
                return false;
            }
#pragma warning disable CA1031 // How it ended was the launch's to handle; only that it ended matters here.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        return true;
    }

    /// <summary>
    /// An instance in a host did not end by itself (IRT §7.3). Twice within <see cref="OwnProcessWindow"/> and an isolated
    /// connection gets a process of its own, so that it takes no other connection down again; a host that may still run it is
    /// shown with the connection. Both until the settings change or the node restarts.
    /// </summary>
    private void OnAbandoned(Connection connection, bool gone)
    {
        var now = _time.GetUtcNow();
        _abandonedSettings = connection.Settings.GetRawText();
        if (!gone)
        {
            _note = KernelMessage.Of("irt.connection.oldInstanceMayRun");
        }
        else if (connection.HostMode == HostMode.Isolated && _lastAbandonment is { } last && now - last <= OwnProcessWindow)
        {
            _ownProcess = true;
            _note = KernelMessage.Of("irt.connection.isolatedDidNotStop");
        }

        _lastAbandonment = now;
    }

    /// <summary>A remote host said what became of an earlier instance of this connection (IHO §9), also after a node restart.</summary>
    private void OnPredecessor(Connection connection, bool mayRun)
    {
        if (mayRun)
        {
            _abandonedSettings = connection.Settings.GetRawText();
            _note = KernelMessage.Of("irt.connection.oldInstanceMayRun");
        }
        else if (_note?.Key == "irt.connection.oldInstanceMayRun")
        {
            _note = null;
        }
    }

    private void ForgetAbandonmentsOfOtherSettings(Connection connection)
    {
        if (_abandonedSettings is { } settings && !string.Equals(settings, connection.Settings.GetRawText(), StringComparison.Ordinal))
        {
            (_abandonedSettings, _lastAbandonment, _ownProcess, _note) = (null, null, false, null);
        }
    }

    /// <summary>Runs a stop or dispose call within the stop timeout; <see langword="false"/> when it did not complete in time.</summary>
    private async Task<bool> BoundedAsync(Func<CancellationToken, Task> call, string operation)
    {
        using var timeout = new CancellationTokenSource(_options.StopTimeout, _time);
        try
        {
            await ConnectorCall.RunAsync(async () =>
            {
                await call(timeout.Token).ConfigureAwait(false);
                return true;
            }, _options.StopTimeout, _time).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            IntegrationLog.ConnectorFaulted(_logger, _connection.Id.Value, operation + ": " + ex.GetType().FullName + ": " + ex.Message);
            return true;
        }
    }

    private async Task DisposeLateAsync(HostedConnector hosted)
    {
        await BoundedAsync(_ => hosted.Connector.DisposeAsync().AsTask(), "dispose").ConfigureAwait(false);
        hosted.Release?.Dispose();
    }

    private void TriggerReconcile(Instance instance, InventorySnapshot? snapshot)
    {
        _describedOnce = true;
        _lastDescribe = _time.GetUtcNow();
        Track(ReconcileWithRetryAsync(instance, snapshot));
    }

    /// <summary>
    /// Describes and reconciles; when it fails, the watchdog tries again after <see cref="ReconcileRetry"/>: a part of the inventory may be in, the rest not.
    /// Not when the registry refused too many items: the same report would end at the same place, so that waits for the usual interval.
    /// </summary>
    private async Task<Result<ReconciliationResult>> ReconcileWithRetryAsync(Instance instance, InventorySnapshot? snapshot)
    {
        var result = await ReconcileAsync(instance, snapshot).ConfigureAwait(false);
        if (!result.IsSuccess && result.Error.Code.Value != RegistryErrors.ReconcileTooManyRefusedCode)
        {
            // Also when the instance is over: its successor does not describe again within the interval.
            Post("reconcile retry", () => _lastDescribe = _time.GetUtcNow() - _connection.DescribeInterval + ReconcileRetry);
        }

        return result;
    }

    /// <summary>The delay before a failed automatic reconciliation is tried again.</summary>
    internal static readonly TimeSpan ReconcileRetry = TimeSpan.FromSeconds(30);

    /// <summary>Describes (unless a snapshot is given) and reconciles; one at a time per connection.</summary>
    private async Task<Result<ReconciliationResult>> ReconcileAsync(Instance instance, InventorySnapshot? snapshot)
    {
        try
        {
            await _inventoryGate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return IntegrationErrors.NotRunning(_connection.Id, "deleted");
        }

        try
        {
            var ct = instance.Stopping.Token;
            var since = _time.GetUtcNow();
            ShowInventory(new InventoryRun(since, null), LastInventory?.Failure, LastInventory?.LeftOut);
            if (snapshot is null)
            {
                if (instance.Hosted is not { } hosted)
                {
                    return IntegrationErrors.NotRunning(_connection.Id, ConnectionColumns.StateText(Status.State));
                }

                try
                {
                    snapshot = await ConnectorCall.RunAsync(() => hosted.Connector.DescribeAsync(ct).AsTask(), _options.DescribeTimeout, _time)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return IntegrationErrors.NotRunning(_connection.Id, ConnectionColumns.StateText(ConnectionState.Stopping));
                }
                catch (Exception ex)
                {
                    Fault(instance, ex, "describe");
                    return Error.Internal("describe failed: " + HostingErrors.ExceptionTypeOf(ex));
                }
            }

            // Described by an instance that is over meanwhile: its successor's description counts.
            if (instance.Services?.End.Refuses() == true)
            {
                return IntegrationErrors.NotRunning(_connection.Id, ConnectionColumns.StateText(ConnectionState.Stopping));
            }

            instance.Reconciling = true;
            try
            {
                // A version on trial creates and orphans nothing: what it sees differently must not outlive a rollback.
                var (target, seen) = Volatile.Read(ref _canary) ? (Connection with { AutoImport = false }, snapshot with { IsComplete = false }) : (Connection, snapshot);
                var progress = new InventoryObserver(p => ShowInventory(new InventoryRun(since, p), LastInventory?.Failure, p.LeftOut ?? LastInventory?.LeftOut));
                var result = await _services.Inventory.ReconcileAsync(target, seen, progress, ct).ConfigureAwait(false);
                ShowInventory(null, result.IsSuccess ? null : FailureOf(result.Error), result.IsSuccess ? result.Value.LeftOut : LastInventory?.LeftOut);
                if (result.IsSuccess && instance.Services is not null)
                {
                    instance.Described = true;
                }

                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Between two parts of a long import (REG §8): what is in stays, the next reconciliation goes on from there.
                return IntegrationErrors.NotRunning(_connection.Id, ConnectionColumns.StateText(ConnectionState.Stopping));
            }
            catch (Exception ex)
            {
                IntegrationLog.RuntimeOperationFailed(_logger, ex, _connection.Id.Value, "reconcile");
                var error = Error.Internal("reconcile failed: " + ex.GetType().Name);
                ShowInventory(null, FailureOf(error), LastInventory?.LeftOut);
                return error;
            }
            finally
            {
                instance.Reconciling = false;
                if (instance.Services is not null)
                {
                    RebuildMap(instance);
                    Signal();
                }
            }
        }
        finally
        {
            // Ended with its instance, or not described (the state of the connection says why): neither is a failure to take it over.
            ShowInventory(null, LastInventory?.Failure, LastInventory?.LeftOut);
            _inventoryGate.Release();
        }
    }

    /// <summary>What the status says of the inventory; written only by who holds the inventory gate.</summary>
    private void ShowInventory(InventoryRun? run, InventoryFailure? failure, InventoryLeftOut? leftOut) =>
        Volatile.Write(ref _inventory, run is null && failure is null && leftOut is null ? null : new ConnectionInventory(run, failure) { LeftOut = leftOut });

    private ConnectionInventory? LastInventory => Volatile.Read(ref _inventory);

    private InventoryFailure FailureOf(Error error) => new(_time.GetUtcNow(), new KernelMessage(error.MessageKey, error.Args));

    /// <summary>Tells at once: <see cref="Progress{T}"/> would tell later and out of order.</summary>
    private sealed class InventoryObserver(Action<InventoryProgress> tell) : IProgress<InventoryProgress>
    {
        public void Report(InventoryProgress value) => tell(value);
    }

    private async Task RefreshAsync(Instance instance, IConnector connector)
    {
        try
        {
            var ct = instance.Stopping.Token;
            if (ConnectorFeatures.Has<IStateRefresh>(connector, out var refresh))
            {
                await ConnectorCall.RunAsync(async () =>
                {
                    await refresh.RefreshAsync(RefreshScope.All, ct).ConfigureAwait(false);
                    return true;
                }, _options.DescribeTimeout, _time).ConfigureAwait(false);
            }

            if (ConnectorFeatures.Has<IEventCatchUp>(connector, out var catchUp))
            {
                await ConnectorCall.RunAsync(async () =>
                {
                    await catchUp.CatchUpAsync(ct).ConfigureAwait(false);
                    return true;
                }, _options.DescribeTimeout, _time).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (instance.Stopping.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex) when (HostingErrors.IsHostUnavailable(ex))
        {
            // The watchdog asks again, as for an inventory: nobody else would after a link that only hiccupped (IHO §5.2).
            Post("refresh retry", () => instance.RefreshDue = _time.GetUtcNow() + ReconcileRetry);
        }
        catch (Exception ex)
        {
            Fault(instance, ex, "refresh");
        }
    }

    /// <summary>
    /// Reloads the device map off the mailbox, one reload at a time: one that read the registry earlier must not swap its map in
    /// after a newer one. The requests made during a reload lead to one more.
    /// </summary>
    private void RebuildMap(Instance instance)
    {
        if (Interlocked.Increment(ref instance.MapRequests) > 1)
        {
            return;
        }

        Track(Task.Run(() =>
        {
            int served;
            do
            {
                served = Volatile.Read(ref instance.MapRequests);
                if (instance.Stopping.IsCancellationRequested)
                {
                    continue;
                }

                // Who asks from here on may know something this reload has read past: that one waits for the next.
                var reload = Interlocked.Exchange(ref instance.NextMapReload, Instance.NewReload());
                try
                {
                    var complete = !instance.Reconciling;
                    instance.Services!.Map.Update(DeviceMapSnapshot.Load(_services.Registry, _connection.Id));
                    instance.Services.Map.MarkRebuilt(complete);
                }
                catch (Exception ex)
                {
                    IntegrationLog.DeviceMapFailed(_logger, ex, _connection.Id.Value);
                }
                finally
                {
                    reload.SetResult();
                }
            }
            while (Interlocked.Add(ref instance.MapRequests, -served) > 0);
        }));
    }

    private async Task<ConnectorCommandResult> ExecuteCoreAsync(ConnectorCommand command, CancellationToken ct)
    {
        if (Running is not { Hosted: { } hosted, Services: { } services } instance)
        {
            return NotGiven();
        }

        if (!ConnectorFeatures.Has<ICommandExecutor>(hosted.Connector, out var executor))
        {
            return ConnectorCommandResult.NotSupported();
        }

        if (!services.Map.TryGet(command.Target.Key, out var handle)
            && !(InRegistry(command.Target.Key) && await ReloadedAsync(instance, command.Deadline, ct).ConfigureAwait(false) && services.Map.TryGet(command.Target.Key, out handle)))
        {
            return instance.Stopping.IsCancellationRequested
                ? NotGiven()
                : ConnectorCommandResult.Failed(FailureCategory.InvalidState, ConnectorMessage.Of(CommandNotDone.NotImported));
        }

        services.Sink.OnCommand(command.Target.Key);
        var outcome = await GuardedAsync(instance, [command.CommandId], command.Deadline,
            async token => (IReadOnlyList<ConnectorCommandResult>)[await executor.ExecuteAsync(command with { Target = handle }, token).ConfigureAwait(false)], ct)
            .ConfigureAwait(false);
        services.Sink.OnCommand(command.Target.Key);
        return outcome.Results?[0] ?? outcome.Failure!;
    }

    /// <summary>Whether the registry has a device that the connector is to know: the device map follows the registry a moment later.</summary>
    private bool InRegistry(DeviceKey key) =>
        _services.Registry.GetServersOfConnection(_connection.Id).FirstOrDefault(s => s.NativeId == key.ServerNativeId) is { } server
        && _services.Registry.FindDeviceByNativeId(server.Id, key.NativeId).TryGetValue(out var device, out _)
        && device is { Enabled: true, Orphaned: false };

    /// <summary>
    /// Waits for a reload of the device map that begins after this call; whoever asks meanwhile shares it. It takes at most half of the time left, so that the
    /// command ends as not sent and not, at its deadline, as one whose outcome is not known.
    /// </summary>
    /// <returns><see langword="false"/> when the time or the instance ended first.</returns>
    private async Task<bool> ReloadedAsync(Instance instance, DateTimeOffset deadline, CancellationToken ct)
    {
        var patience = (deadline - _time.GetUtcNow()) / 2;
        if (patience <= TimeSpan.Zero)
        {
            return false;
        }

        var reload = Volatile.Read(ref instance.NextMapReload).Task;
        RebuildMap(instance);
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(ct, instance.Stopping.Token);
        try
        {
            await reload.WaitAsync(patience, _time, ends.Token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The answer for a command the connector never had: when the connection moves to another node, that node sends it, and when this node stops, the next one or the next start; otherwise the connection is down.</summary>
    private ConnectorCommandResult NotGiven() =>
        ConnectorCommandResult.Failed(FailureCategory.ConnectionDown, ConnectorMessage.Of(Volatile.Read(ref _owned) && !Volatile.Read(ref _shutdown) ? "connectionDown" : CommandNotDone.NotGiven));

    private static bool TryResolveAll(Instance instance, IReadOnlyList<ConnectorCommand> commands, out List<ConnectorCommand> resolved)
    {
        resolved = new List<ConnectorCommand>(commands.Count);
        foreach (var command in commands)
        {
            if (instance.Services is null || !instance.Services.Map.TryGet(command.Target.Key, out var handle))
            {
                return false;
            }

            resolved.Add(command with { Target = handle });
        }

        return true;
    }

    /// <summary>
    /// Calls the connector through its request gate, cancelled at the deadline. The caller gets its answer at the
    /// deadline even if the connector ignores cancellation; the call stays tracked until it really ends, so the
    /// watchdog restarts a connector whose call hangs past deadline + 30 s.
    /// </summary>
    private async Task<(IReadOnlyList<ConnectorCommandResult>? Results, ConnectorCommandResult? Failure)> GuardedAsync(Instance instance,
        IReadOnlyList<Guid> ids, DateTimeOffset deadline, Func<CancellationToken, Task<IReadOnlyList<ConnectorCommandResult>>> call, CancellationToken ct)
    {
        var remaining = deadline - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return (null, ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of("deadlineExceeded")));
        }

        using var atDeadline = new CancellationTokenSource(remaining, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, atDeadline.Token, instance.Stopping.Token);
        foreach (var id in ids)
        {
            instance.Commands[id] = deadline;
        }

        var token = linked.Token;
        var taken = 0; // 0 = waits at the gate, 1 = given to the connector, 2 = given up: whoever comes first decides, so a command is never both given and sent back
        var task = Task.Run(() => instance.Services!.Gate.RunAsync(
            CommandPriority.Normal,
            async t =>
            {
                if (Interlocked.CompareExchange(ref taken, 1, 0) != 0)
                {
                    throw new OperationCanceledException(t);
                }

                return await call(t).ConfigureAwait(false);
            },
            token).AsTask(), CancellationToken.None);
        _ = task.ContinueWith(_ =>
        {
            foreach (var id in ids)
            {
                instance.Commands.TryRemove(id, out DateTimeOffset _);
            }

            instance.SignalCommandEnded();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            return (await task.WaitAsync(token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (task.IsCompletedSuccessfully)
        {
            // The connector answered. The stop that waited for this answer goes on at once, and can end the wait before the answer is handed on.
            return (await task.ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (atDeadline.IsCancellationRequested)
        {
            return (null, ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of("deadlineExceeded")));
        }
        catch (OperationCanceledException)
        {
            // The connector stops. One that was given to it may have reached the system; one that still waited at the gate has not.
            return (null, Interlocked.CompareExchange(ref taken, 2, 0) == 0
                ? NotGiven()
                : ConnectorCommandResult.Failed(FailureCategory.ConnectionDown, ConnectorMessage.Of(CommandNotDone.Interrupted)));
        }
        catch (Exception ex)
        {
            Fault(instance, ex, "command");
            return (null, ConnectorCommandResult.Failed(FailureCategory.InternalError, ConnectorMessage.Of("connectorError")));
        }
    }

    /// <summary>The health reason by which a connector says it cannot read its event cursor and starts from now (INT §7.3).</summary>
    internal const string CursorGapReason = "cursorGap";

    /// <summary>
    /// The store of a version on trial: once it reported <c>Connected</c>, that fact is stored before it can move a cursor, so
    /// that no rollback, after a crash or not, rewinds over recorded events.
    /// </summary>
    private sealed class TrialStore(IConnectionStore inner, Instance instance, Func<Task> connected) : IConnectionStore, IConditionalStore
    {
        public ValueTask<byte[]?> GetAsync(string key, CancellationToken ct) => inner.GetAsync(key, ct);

        public async ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct)
        {
            await NoteAsync().ConfigureAwait(false);
            await inner.SetAsync(key, value, ct).ConfigureAwait(false);
        }

        public async ValueTask DeleteAsync(string key, CancellationToken ct)
        {
            await NoteAsync().ConfigureAwait(false);
            await inner.DeleteAsync(key, ct).ConfigureAwait(false);
        }

        public async ValueTask<bool> ReplaceAsync(string key, ReadOnlyMemory<byte>? value, IReadOnlyCollection<byte[]> known, CancellationToken ct)
        {
            await NoteAsync().ConfigureAwait(false);
            return await ((IConditionalStore)inner).ReplaceAsync(key, value, known, ct).ConfigureAwait(false);
        }

        private Task NoteAsync() => instance.ReportedConnected ? connected() : Task.CompletedTask;
    }

    /// <summary>One connector instance and its services.</summary>
    internal sealed class Instance(int generation, Connection connection)
    {
        public int Generation { get; } = generation;

        public Connection Connection { get; } = connection;

        public CancellationTokenSource Stopping { get; } = new();

        private TaskCompletionSource _commandEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets or sets a value indicating whether the teardown lets the commands in flight end first.</summary>
        public volatile bool Drain;

        /// <summary>How long <see cref="Drain"/> waits in all; set before it. <see langword="null"/>: to the deadline of each command.</summary>
        public TimeSpan? DrainLimit;

        /// <summary>Gets or sets a value indicating whether the teardown gave up on the instance.</summary>
        public volatile bool LeftRunning;

        /// <summary>Gets or sets a value indicating whether an inventory of this instance was reconciled.</summary>
        public volatile bool Described;

        /// <summary>When a refresh is asked for again that the host did not answer; read and written by the mailbox only.</summary>
        public DateTimeOffset? RefreshDue;

        /// <summary>Gets or sets a value indicating whether an inventory is being written: the registry may have only a part of it.</summary>
        public volatile bool Reconciling;

        /// <summary>Gets a value indicating whether the instance runs a version on trial.</summary>
        public bool Trial { get; init; }

        public volatile bool ReportedConnected;

        public Task CommandEnded => Volatile.Read(ref _commandEnded).Task;

        public void SignalCommandEnded() => Interlocked.Exchange(ref _commandEnded, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

        public Task Launch { get; set; } = Task.CompletedTask;

        public HostedConnector? Hosted { get; set; }

        public InstanceServices? Services { get; set; }

        public bool InitializeCalled { get; set; }

        public bool Abandoned { get; set; }

        /// <summary>Gets or sets the InitializeAsync or StartAsync of the connector made last.</summary>
        public Task Call { get; set; } = Task.CompletedTask;

        public bool OwnProcess { get; set; }

        public bool SilenceWarned { get; set; }

        public ConcurrentDictionary<Guid, DateTimeOffset> Commands { get; } = new();

        public static TaskCompletionSource NewReload() => new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable SA1401 // Fields used with Interlocked.
        public long LastActivity;

        /// <summary>The requests for a reload of the device map that the running reload has not served yet; 0: none runs.</summary>
        public int MapRequests;

        /// <summary>Ends with the next reload of the device map that begins, also when that fails.</summary>
        public TaskCompletionSource NextMapReload = NewReload();
#pragma warning restore SA1401
    }
}

/// <summary>Runs connector code off the caller's thread, bounded by a timeout measured with the node's <see cref="TimeProvider"/>.</summary>
internal static class ConnectorCall
{
    /// <summary>Runs <paramref name="call"/>; throws <see cref="TimeoutException"/> when it has not completed within <paramref name="timeout"/> (the call goes on, abandoned).</summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> call, TimeSpan timeout, TimeProvider time)
    {
        // Task.Run: a connector that blocks synchronously before its first await is bounded too.
        var task = Task.Run(call);
        try
        {
            return await task.WaitAsync(timeout, time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Observe a late failure of the abandoned call.
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }
}
