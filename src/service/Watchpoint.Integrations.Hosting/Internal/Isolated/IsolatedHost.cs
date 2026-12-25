using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.HostProtocol;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.Integrations.Hosting.Internal.Isolated;

/// <summary>What an isolated host needs from the node: settings, launcher, endpoint, clock, logs and observers.</summary>
internal sealed record HostEnvironment(HostingOptions Options, IHostLauncher Launcher, HostLinkEndpoint Endpoint, TimeProvider Time, ILogger Logger,
    IReadOnlyList<IHostObserver> Observers)
{
    /// <summary>Gets the name of the resource limiter of the machine (host details).</summary>
    public string Limiter => Launcher is ProcessHostLauncher process ? process.Limiter.Name : "none";
}

/// <summary>
/// One isolated host process of a group key and its supervision (IHO §6.2): started on first use with a one-time token, ready
/// when its session opens (else killed after <see cref="HostingOptions.ReadyTimeout"/>), killed as hung when its status stops
/// (<see cref="HostingOptions.LivenessTimeout"/>) or a connector instance hangs, restarted after a failure with the delays of
/// <see cref="HostingOptions.RestartDelays"/> while instances need it, faulted for a cooldown after a crash loop, and stopped
/// when idle. Every change is a timeline event. Instances attached to the host are initialized again when it comes back.
/// </summary>
internal sealed class IsolatedHost(string key, HostEnvironment env) : IConnectorHost
{
    private const int TimelineCapacity = 200;
    private readonly Lock _lock = new();
    private readonly HashSet<RemoteConnector> _instances = [];
    private readonly Queue<DateTimeOffset> _failures = new();
    private readonly LinkedList<HostTimelineEvent> _timeline = new();
    private HostState _state = HostState.Stopped;
    private TaskCompletionSource<NodeHostSession>? _ready;
    private NodeHostSession? _session;
    private IHostProcess? _process;
    private Task _watching = Task.CompletedTask;
    private byte[]? _token;
    private int _generation;
    private int _restartIndex;
    private int _restarts;
    private long _readyAt;
    private bool _retryAfterCooldown;
    private bool _nodeStopping;
    private bool _startAfterStop;
    private string? _killReason;
    private ITimer? _timer;
    private ITimer? _liveness;
    private HostResourceLimits? _limits;
    private string _architecture = IsolationGroups.AnyArchitecture;
    private bool _disabled;
    private (string Version, string Os, string Arch)? _software;
    private DateTimeOffset? _lastSeen;

    public string Key { get; } = key;

    /// <summary>Gets the host id: stable for its group key on this machine (<see cref="HostIds.Isolated"/>).</summary>
    public Guid HostId { get; } = HostIds.Isolated(System.Environment.MachineName, key);

    public string Id => HostId.ToString("D");

    /// <summary>Gets whether the host may run (an administrator can disable it, IHO §7).</summary>
    public bool Enabled
    {
        get
        {
            lock (_lock)
            {
                return !_disabled;
            }
        }
    }

    public HostState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    public NodeHostSession? Session => _session;

    /// <summary>Gets the resource limits the host is started with: those of its instances merged (IHO §6.3).</summary>
    public HostResourceLimits Limits => _limits ?? HostResourceLimits.Default;

    /// <summary>Gets the resource limiter applying them.</summary>
    public string Limiter => env.Limiter;

    /// <summary>Gets the process id the host gave in its Hello (while ready).</summary>
    public int? ProcessId { get; private set; }

    public IHostProcess? Process => _process;

    /// <summary>Gets the restarts after failures since the node started.</summary>
    public int Restarts => Volatile.Read(ref _restarts);

    /// <summary>Gets the instances that run (or will run again) in this host.</summary>
    public int InstanceCount
    {
        get
        {
            lock (_lock)
            {
                return _instances.Count;
            }
        }
    }

    /// <summary>Gets the newest timeline events, oldest first.</summary>
    public IReadOnlyList<HostTimelineEvent> Timeline
    {
        get
        {
            lock (_lock)
            {
                return [.. _timeline];
            }
        }
    }

    private HostingOptions Options => env.Options;

    private TimeProvider Time => env.Time;

    /// <summary>The open session; starts the host when it is stopped and waits while it starts or backs off.</summary>
    /// <exception cref="HostLinkException">The host failed to start (this attempt), is in a crash loop, or the node is stopping.</exception>
    public async Task<NodeHostSession> GetSessionAsync(CancellationToken ct)
    {
        Task<NodeHostSession> ready;
        lock (_lock)
        {
            if (_state == HostState.Ready && _session is { HasEnded: false } session)
            {
                return session;
            }

            if (_nodeStopping)
            {
                throw new HostLinkException(HostingErrors.HostUnavailable, Model.FailureCategory.ConnectionDown, $"Host {Id} is stopping with the node.");
            }

            if (_state == HostState.Faulted)
            {
                throw CrashLoop();
            }

            if (_disabled)
            {
                throw Disabled();
            }

            ready = Waiters();
            if (_state == HostState.Stopped)
            {
                Start();
            }
            else if (_state == HostState.Stopping)
            {
                _startAfterStop = true;
            }
        }

        return await ready.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>An instance will run in this host: its limits and build apply from the host's next start.</summary>
    public void Require(IsolatedConnectorSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        lock (_lock)
        {
            _limits = _limits is { } limits ? limits.Merge(spec.Limits) : spec.Limits;
            _architecture = spec.HostArchitecture;
        }
    }

    /// <summary>An instance runs in this host from now on: the host is restarted for it after a failure, and not stopped as idle.</summary>
    public void Attach(RemoteConnector instance)
    {
        lock (_lock)
        {
            _instances.Add(instance);
            if (_state == HostState.Ready)
            {
                // A pending idle stop no longer applies.
                CancelTimer();
            }
        }
    }

    /// <summary>The instance is disposed: once the host has none, it stops after <see cref="HostingOptions.IdleStopDelay"/>.</summary>
    public void Detach(RemoteConnector instance)
    {
        lock (_lock)
        {
            if (_instances.Remove(instance) && _instances.Count == 0 && _state == HostState.Ready)
            {
                SetTimer(Options.IdleStopDelay, _generation, OnIdle);
            }
        }
    }

    /// <summary>Checks the one-time token (constant time) and forgets it.</summary>
    public bool TakeToken(string token)
    {
        lock (_lock)
        {
            if (_token is not { } expected)
            {
                return false;
            }

            var ok = CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(token));
            if (ok)
            {
                _token = null;
            }

            return ok;
        }
    }

    /// <summary>The host's session opened: the host is ready; instances that ran in its previous process are initialized again.</summary>
    public void OnSessionOpened(NodeHostSession session, int processId)
    {
        RemoteConnector[] restarted;
        TaskCompletionSource<NodeHostSession>? ready;
        int generation;
        lock (_lock)
        {
            generation = _generation;
            _session = session;
            ProcessId = processId;
            _state = HostState.Ready;
            _readyAt = Time.GetTimestamp();
            _retryAfterCooldown = false;
            CancelTimer();
            _liveness?.Dispose();
            var check = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, Options.LivenessTimeout.Ticks / 6));
            _liveness = Time.CreateTimer(_ => CheckLiveness(generation), null, check, check);
            (ready, _ready) = (_ready, null);
            restarted = [.. _instances];
            Record("ready", $"pid {processId}");
            if (_instances.Count == 0)
            {
                SetTimer(Options.IdleStopDelay, generation, OnIdle);
            }
        }

        session.Detached = s => OnDetached(s, generation);
        session.StatusReceived = OnStatus;
        _ = WatchSessionAsync(session, generation);
        ready?.TrySetResult(session);
        foreach (var instance in restarted)
        {
            instance.OnHostRestarted(session);
        }
    }

    /// <summary>
    /// A host whose link dropped reconnects with its resume token (IHO §5.4): within the window, its session goes on on the new
    /// link; when the session cannot be resumed it gets a new one and its instances are initialized again. Returns
    /// <see langword="null"/> (refused) for an unknown token or a session that has ended.
    /// </summary>
    public Task? Resume(Hello hello, uint protocol, IAsyncStreamReader<HostToNode> reader, IAsyncStreamWriter<NodeToHost> writer, CancellationToken ct)
    {
        NodeHostSession session;
        var fresh = new NodeHostSession(Id, Options, Time, env.Logger);
        lock (_lock)
        {
            if (_state != HostState.Ready || _session is not { HasEnded: false, IsAttached: false } detached || !detached.Matches(hello.ResumeToken))
            {
                return null;
            }

            session = detached;
            CancelTimer();
            if (session.TryResume(hello.LastNodeSeq, reader, writer, ct) is { } resumed)
            {
                Record("resumed", $"after seq {hello.LastNodeSeq}");
                return resumed;
            }

            // What the host missed is no longer kept: a new session, the connections start again from scratch.
            _session = fresh;
        }

        session.Close();
        var running = fresh.RunAsync(protocol, reader, writer, ct);
        OnSessionOpened(fresh, hello.ProcessId);
        return running;
    }

    /// <summary>The host's session was refused (protocol version): this start failed.</summary>
    public void Fail(HostLinkException error)
    {
        lock (_lock)
        {
            _killReason = error.Code;
            _ready?.TrySetException(error);
            _process?.Kill();
        }
    }

    /// <summary>A connector instance of the host stopped answering (consecutive timeouts, stop timeout): the host is killed and restarted.</summary>
    public void ReportHung(string reason)
    {
        lock (_lock)
        {
            if (_state != HostState.Ready || _process is not { } process)
            {
                return;
            }

            HostingLog.HostHung(env.Logger, Id, reason);
            Record("hung", reason);
            _killReason = "hung";
            process.Kill();
        }
    }

    /// <summary>
    /// Kills the process of an instance that does not end by itself, and completes when it has ended. Not a failure of the host:
    /// nothing counts towards the crash loop, and the other instances run again in a new process at once.
    /// </summary>
    public async Task<bool> AbandonAsync(RemoteConnector instance, NodeHostSession? session)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Task exited;
        NodeHostSession? ended = null;
        lock (_lock)
        {
            _instances.Remove(instance);
            if (session is null)
            {
                return true;
            }

            if (_state == HostState.Ready && ReferenceEquals(session, _session) && _process is { } process)
            {
                var reason = $"connection {instance.Spec.ConnectionId}: the instance did not stop";
                HostingLog.HostHung(env.Logger, Id, reason);
                Record("abandoned", reason);
                _state = HostState.Stopping;
                _startAfterStop = _instances.Count > 0;
                (ended, _session) = (_session, null);
                exited = _watching;
                process.Kill();
            }
            else if (_state == HostState.Stopping)
            {
                exited = _watching;
            }
            else
            {
                return true; // Its process has ended already.
            }
        }

        ended?.Close();
        await exited.ConfigureAwait(false);
        return true;
    }

    /// <summary>Restarts the host by hand (also from a crash loop): failures are forgotten. Returns whether it is enabled.</summary>
    public bool Restart()
    {
        lock (_lock)
        {
            if (_disabled)
            {
                return false;
            }

            if (_nodeStopping)
            {
                return true;
            }

            _failures.Clear();
            _restartIndex = 0;
            _retryAfterCooldown = false;
            switch (_state)
            {
                case HostState.Ready or HostState.Starting when _process is { } process:
                    _killReason = "restart";
                    process.Kill();
                    break;
                case HostState.Backoff or HostState.Faulted or HostState.Stopped:
                    CancelTimer();
                    Start();
                    break;
                case HostState.Stopping:
                    _startAfterStop = true;
                    break;
            }
        }

        Record("restartRequested", "by an administrator", locked: false);
        return true;
    }

    /// <summary>
    /// Enables or disables the host (IHO §7). Disabled, it is stopped and not started again, and its instances' connections are
    /// faulted (<c>irt.host.disabled</c>); enabled again, it starts for the instances it has and they initialize again in it.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        IHostProcess? stop = null;
        RemoteConnector[] faulted = [];
        lock (_lock)
        {
            if (_disabled == !enabled)
            {
                return;
            }

            _disabled = !enabled;
            if (!enabled)
            {
                CancelTimer();
                _ready?.TrySetException(Disabled());
                _ready = null;
                _startAfterStop = false;
                faulted = [.. _instances];
                if (_process is { } process && _state is HostState.Ready or HostState.Starting)
                {
                    _state = HostState.Stopping;
                    stop = process;
                }
                else if (_state is HostState.Backoff or HostState.Faulted)
                {
                    _state = HostState.Stopped;
                }

                Record("disabled", "by an administrator");
            }
            else
            {
                _failures.Clear();
                _restartIndex = 0;
                _retryAfterCooldown = false;
                Record("enabled", "by an administrator");
                if (_instances.Count > 0 && !_nodeStopping)
                {
                    if (_state == HostState.Stopped)
                    {
                        Start();
                    }
                    else if (_state == HostState.Stopping)
                    {
                        _startAfterStop = true;
                    }
                }
            }
        }

        foreach (var instance in faulted)
        {
            instance.OnHostFaulted(HostingErrors.ConnectionHostDisabled);
        }

        if (stop is not null)
        {
            _ = StopProcessAsync(stop, "disabled", Options.ShutdownGrace, CancellationToken.None);
        }
    }

    /// <summary>Marks a host created stopped as disabled (it was disabled before this node started; nothing to record).</summary>
    public void StartDisabled()
    {
        lock (_lock)
        {
            _disabled = true;
        }
    }

    /// <summary>Remembers what the host reported in its Hello (shown by the registry).</summary>
    public void Describe(string version, string os, string arch)
    {
        lock (_lock)
        {
            _software = (version, os, arch);
        }
    }

    /// <summary>The host at this moment.</summary>
    public IsolatedHostSnapshot Snapshot()
    {
        lock (_lock)
        {
            var status = _session?.LastStatus is { } last
                ? new IsolatedHostStatus(last.CpuPercent, last.WorkingSetBytes, last.ManagedBytes, (int)last.Threads, (long)last.BufferedObservations)
                : null;
            return new IsolatedHostSnapshot(HostId, Key, _state, !_disabled, [.. _instances.Select(i => i.Spec.ConnectionId).Distinct()], Limits, Limiter)
            {
                ProcessId = _state == HostState.Ready ? ProcessId : null,
                Version = _software?.Version,
                Os = _software?.Os,
                Arch = _software?.Arch,
                Restarts = Restarts,
                Status = _state == HostState.Ready ? status : null,
                LastSeen = _lastSeen,
            };
        }
    }

    /// <summary>Asks the host to stop its connections and exit; kills it 10 s after <paramref name="grace"/>. It is not restarted.</summary>
    public async Task ShutdownAsync(TimeSpan grace, CancellationToken ct)
    {
        IHostProcess? process;
        Task watching;
        lock (_lock)
        {
            _nodeStopping = true;
            CancelTimer();
            process = _process;
            _ready?.TrySetException(new HostLinkException(HostingErrors.HostUnavailable, Model.FailureCategory.ConnectionDown, $"Host {Id} is stopping with the node."));
            if (process is null || _state == HostState.Stopped)
            {
                _state = HostState.Stopped;
                return;
            }

            _state = HostState.Stopping;
            watching = _watching;
        }

        await StopProcessAsync(process, "node stopping", grace, ct).ConfigureAwait(false);

        // The exit is recorded and the host stopped by the watcher of the process, which waits for the same exit: without this
        // the shutdown could end first. A host that was waiting for its restart has no exit left to record.
        await watching.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_lock)
        {
            if (_state == HostState.Stopping && watching.IsCompleted)
            {
                _state = HostState.Stopped;
            }
        }
    }

    private void Start()
    {
        var tokenText = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        _token = Encoding.UTF8.GetBytes(tokenText);
        _session = null;
        _killReason = null;
        var generation = ++_generation;
        _state = HostState.Starting;
        _ = Waiters();
        if (_process is { } previous)
        {
            previous.Dispose();
        }

        HostingLog.HostStarting(env.Logger, Id, Key);
        Record("starting", Key);
        IHostProcess process;
        try
        {
            process = _process = env.Launcher.Launch(Id, env.Endpoint.Address, tokenText, new HostStart(Limits, _architecture));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            _process = null;
            OnFailure(generation, "startFailed", ex.Message, null, []);
            return;
        }

        SetTimer(Options.ReadyTimeout, generation, OnReadyTimeout);
        _watching = WatchExitAsync(process, generation);
    }

    private Task<NodeHostSession> Waiters() =>
        (_ready ??= new TaskCompletionSource<NodeHostSession>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private async Task WatchExitAsync(IHostProcess process, int generation)
    {
        var code = await process.Exited.ConfigureAwait(false);
        lock (_lock)
        {
            if (generation != _generation)
            {
                return;
            }

            _liveness?.Dispose();
            _liveness = null;
            if (_state == HostState.Stopping)
            {
                Record("stopped", $"exit code {code}");
                _state = HostState.Stopped;
                _process = null;
                process.Dispose();
                if (_startAfterStop && !_nodeStopping && !_disabled)
                {
                    _startAfterStop = false;
                    Start();
                }

                return;
            }

            // What the limiter saw (memoryLimit) explains the end better than the node's own kill after the link dropped.
            var reason = _killReason == "restart" ? _killReason : process.ExitReason ?? _killReason ?? "exited";
            if (reason == "restart")
            {
                Record("exited", $"exit code {code} (restart)");
                Start();
                return;
            }

            OnFailure(generation, reason, $"exit code {code}", code, process.StderrTail);
        }
    }

    /// <summary>The link dropped: the host has <see cref="HostingOptions.ResumeWindow"/> to resume its session, else it is restarted.</summary>
    private void OnDetached(NodeHostSession session, int generation)
    {
        lock (_lock)
        {
            if (generation != _generation || _state != HostState.Ready || !ReferenceEquals(session, _session))
            {
                return;
            }

            Record("linkLost", $"waiting {Options.ResumeWindow} for the host to resume");
            SetTimer(Options.ResumeWindow, generation, _ =>
            {
                if (ReferenceEquals(session, _session) && !session.IsAttached && _process is { } process)
                {
                    _killReason = "linkLost";
                    session.Close();
                    process.Kill();
                }
            });
        }
    }

    private async Task WatchSessionAsync(NodeHostSession session, int generation)
    {
        await session.Ended.ConfigureAwait(false);
        lock (_lock)
        {
            // The session ended while the process runs: without a session the host is of no use.
            if (generation == _generation && _state == HostState.Ready && ReferenceEquals(session, _session) && _process is { } process)
            {
                _killReason ??= "linkLost";
                process.Kill();
            }
        }
    }

    /// <summary>A start failed or the host exited: restart after a delay, or crash loop; nothing to restart without instances.</summary>
    private void OnFailure(int generation, string reason, string detail, int? exitCode, IReadOnlyList<string> stderrTail)
    {
        CancelTimer();
        var lost = _session;
        _session = null;
        lost?.Close();
        var now = Time.GetUtcNow();
        Record(new HostTimelineEvent(now, exitCode is null ? reason : "exited", reason == "exited" ? detail : $"{reason}, {detail}") { ExitCode = exitCode, StderrTail = stderrTail });
        _ready?.TrySetException(new HostLinkException(HostingErrors.HostStartFailed, Model.FailureCategory.InternalError, $"Host {Id} failed ({reason}: {detail})."));
        _ready = null;
        if (_readyAt != 0 && Time.GetElapsedTime(_readyAt) >= Options.RestartDelays[^1])
        {
            // It ran long enough: the delays start over.
            _restartIndex = 0;
        }

        _readyAt = 0;
        while (_failures.TryPeek(out var oldest) && now - oldest > Options.CrashLoopWindow)
        {
            _failures.Dequeue();
        }

        _failures.Enqueue(now);
        if (_retryAfterCooldown || _failures.Count >= Options.CrashLoopCount)
        {
            _state = HostState.Faulted;
            HostingLog.HostCrashLoop(env.Logger, Id, Options.CrashLoopCooldown);
            Record("crashLoop", $"{_failures.Count} failures; faulted for {Options.CrashLoopCooldown}");
            SetTimer(Options.CrashLoopCooldown, generation, OnCooldown);
            foreach (var instance in _instances)
            {
                instance.OnHostFaulted();
            }

            return;
        }

        if (_instances.Count == 0)
        {
            HostingLog.HostExited(env.Logger, Id, exitCode ?? -1, reason, "next use");
            _state = HostState.Stopped;
            return;
        }

        var delay = Options.RestartDelays[Math.Min(_restartIndex++, Options.RestartDelays.Count - 1)];
        HostingLog.HostExited(env.Logger, Id, exitCode ?? -1, reason, delay.ToString());
        _state = HostState.Backoff;
        Record("restartScheduled", $"in {delay}");
        SetTimer(delay, generation, _ =>
        {
            Interlocked.Increment(ref _restarts);
            Start();
        });
    }

    private void OnReadyTimeout(int generation)
    {
        if (_state == HostState.Starting && _process is { } process)
        {
            _killReason = "readyTimeout";
            Record("readyTimeout", $"no session within {Options.ReadyTimeout}");
            _ready?.TrySetException(new HostLinkException(HostingErrors.HostStartFailed, Model.FailureCategory.Timeout, $"Host {Id} did not open its session within {Options.ReadyTimeout}."));
            _ready = null;
            process.Kill();
        }
    }

    private void OnCooldown(int generation)
    {
        // One more try; failing again before it is ready faults it again at once.
        _retryAfterCooldown = true;
        _failures.Clear();
        if (_instances.Count > 0 || _ready is not null)
        {
            Start();
        }
        else
        {
            _state = HostState.Stopped;
        }
    }

    private void OnIdle(int generation)
    {
        if (_state != HostState.Ready || _instances.Count > 0 || _process is not { } process)
        {
            return;
        }

        _state = HostState.Stopping;
        Record("idleStop", $"no instance for {Options.IdleStopDelay}");
        _ = StopProcessAsync(process, "idle", Options.ShutdownGrace, CancellationToken.None);
    }

    private void CheckLiveness(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation || _state != HostState.Ready || _session is not { IsAttached: true } session || _process is not { } process)
            {
                return;
            }

            var silent = Time.GetElapsedTime(session.LastStatusTimestamp);
            if (silent >= Options.LivenessTimeout)
            {
                HostingLog.HostHung(env.Logger, Id, $"no status for {silent}");
                Record("hung", $"no status for {silent}");
                _killReason = "hung";
                process.Kill();
            }
        }
    }

    private async Task StopProcessAsync(IHostProcess process, string reason, TimeSpan grace, CancellationToken ct)
    {
        _session?.Shutdown(reason, grace);
        try
        {
            await process.Exited.WaitAsync(grace + TimeSpan.FromSeconds(10), Time, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            process.Kill();
        }
    }

    private void OnStatus()
    {
        lock (_lock)
        {
            _lastSeen = Time.GetUtcNow();
        }

        foreach (var observer in env.Observers)
        {
            try
            {
                observer.OnHostStatus(Id);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                HostingLog.ObserverFailed(env.Logger, Id, ex);
            }
        }
    }

    private HostLinkException Disabled() =>
        new(HostingErrors.HostDisabled, Model.FailureCategory.ConnectionDown, $"Host {Id} is disabled.");

    private HostLinkException CrashLoop() =>
        new(HostingErrors.HostCrashLoop, Model.FailureCategory.InternalError, $"Host {Id} is in a crash loop; it is faulted for {Options.CrashLoopCooldown}.");

    private void SetTimer(TimeSpan due, int generation, Action<int> callback)
    {
        CancelTimer();
        _timer = Time.CreateTimer(_ =>
        {
            lock (_lock)
            {
                if (generation == _generation && !_nodeStopping)
                {
                    callback(generation);
                }
            }
        }, null, due, Timeout.InfiniteTimeSpan);
    }

    private void CancelTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private void Record(string kind, string detail, bool locked = true)
    {
        if (locked)
        {
            Record(new HostTimelineEvent(Time.GetUtcNow(), kind, detail));
            return;
        }

        lock (_lock)
        {
            Record(new HostTimelineEvent(Time.GetUtcNow(), kind, detail));
        }
    }

    private void Record(HostTimelineEvent timelineEvent)
    {
        _timeline.AddLast(timelineEvent);
        while (_timeline.Count > TimelineCapacity)
        {
            _timeline.RemoveFirst();
        }

        foreach (var observer in env.Observers)
        {
            try
            {
                observer.OnHostEvent(Id, Key, _state, timelineEvent);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                HostingLog.ObserverFailed(env.Logger, Id, ex);
            }
        }
    }
}
