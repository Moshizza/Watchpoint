using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>
/// Keeps one helper process alive with the rules of isolated hosts (IHO §6.2), for processes other than integration hosts (the
/// script host, SCR §4): started with a one-time token in its environment; ready when its session opens (else killed after
/// <see cref="ProcessSupervisorSettings.ReadyTimeout"/>); killed as hung when it stays silent for
/// <see cref="ProcessSupervisorSettings.LivenessTimeout"/>; restarted after a failure with
/// <see cref="ProcessSupervisorSettings.RestartDelays"/>; faulted for a cooldown after a crash loop. Each start is a
/// generation: messages of an older generation are ignored. Every change is raised as a timeline event.
/// </summary>
public sealed class ProcessSupervisor : IAsyncDisposable
{
    private static readonly TimeSpan _stableRun = TimeSpan.FromMinutes(1);
    private readonly Lock _lock = new();
    private readonly string _name;
    private readonly ProcessSupervisorSettings _settings;
    private readonly IHostProcessLauncher _launcher;
    private readonly Func<string, HostProcessStart> _start;
    private readonly TimeProvider _time;
    private readonly Queue<DateTimeOffset> _failures = new();
    private HostState _state = HostState.Stopped;
    private ISupervisedHostProcess? _process;
    private byte[]? _token;
    private int _generation;
    private int _restartIndex;
    private int _restarts;
    private DateTimeOffset _readyAt;
    private ITimer? _timer;
    private ITimer? _liveness;
    private bool _stopping;

    /// <summary>Initializes a new instance of the <see cref="ProcessSupervisor"/> class.</summary>
    /// <param name="name">The process name (timeline, logs).</param>
    /// <param name="settings">The supervision rules.</param>
    /// <param name="launcher">Starts the process.</param>
    /// <param name="start">How the process is started, given its one-time session token.</param>
    /// <param name="time">The clock.</param>
    public ProcessSupervisor(string name, ProcessSupervisorSettings settings, IHostProcessLauncher launcher, Func<string, HostProcessStart> start, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(time);
        if (settings.RestartDelays.Count == 0)
        {
            throw new ArgumentException("At least one restart delay is needed.", nameof(settings));
        }

        _name = name;
        _settings = settings;
        _launcher = launcher;
        _start = start;
        _time = time;
    }

    /// <summary>Raised for every timeline event, in order, with the state after it. Handlers must not block.</summary>
    public event EventHandler<SupervisorEventArgs>? Changed;

    /// <summary>Gets the process name.</summary>
    public string Name => _name;

    /// <summary>Gets the current state.</summary>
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

    /// <summary>Gets the current generation (incremented at every start).</summary>
    public int Generation
    {
        get
        {
            lock (_lock)
            {
                return _generation;
            }
        }
    }

    /// <summary>Gets the restarts after failures since the supervisor was created.</summary>
    public int Restarts => Volatile.Read(ref _restarts);

    /// <summary>Starts the process if it is stopped (no effect otherwise).</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_state != HostState.Stopped || _stopping)
            {
                return;
            }

            LaunchLocked();
        }
    }

    /// <summary>
    /// Checks the session token a process gave when it opened its session: the one-time token of the current start, compared in
    /// constant time. The token is used up either way.
    /// </summary>
    /// <param name="token">The token from the process.</param>
    /// <returns>The generation of the process, or 0 when refused.</returns>
    public int Accept(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_lock)
        {
            var expected = _token;
            _token = null;
            if (_state != HostState.Starting || expected is null)
            {
                return 0;
            }

            var given = Encoding.UTF8.GetBytes(token);
            return CryptographicOperations.FixedTimeEquals(given, expected) ? _generation : 0;
        }
    }

    /// <summary>Marks the process of <paramref name="generation"/> ready (its session is open).</summary>
    /// <param name="generation">The generation <see cref="Accept"/> returned.</param>
    public void Ready(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation || _state != HostState.Starting)
            {
                return;
            }

            _timer?.Dispose();
            _timer = null;
            _readyAt = _time.GetUtcNow();
            ArmLivenessLocked();
            SetLocked(HostState.Ready, "ready", string.Empty);
        }
    }

    /// <summary>Records a sign of life of the process of <paramref name="generation"/> (its status message).</summary>
    /// <param name="generation">The generation.</param>
    public void Alive(int generation)
    {
        lock (_lock)
        {
            if (generation == _generation && _state == HostState.Ready)
            {
                ArmLivenessLocked();
            }
        }
    }

    /// <summary>The session of the process of <paramref name="generation"/> ended while it should run: it is killed and restarted.</summary>
    /// <param name="generation">The generation.</param>
    public void LinkLost(int generation) => Fail(generation, "linkLost");

    /// <summary>Kills the process of <paramref name="generation"/> for a reason the caller found (it is restarted as after a crash).</summary>
    /// <param name="generation">The generation.</param>
    /// <param name="reason">The reason (timeline detail).</param>
    public void Fail(int generation, string reason)
    {
        ISupervisedHostProcess? kill;
        lock (_lock)
        {
            if (generation != _generation || _state is not (HostState.Starting or HostState.Ready))
            {
                return;
            }

            kill = FailedLocked(reason, exitCode: null, stderr: _process?.StderrTail ?? []);
        }

        kill?.Kill();
        kill?.Dispose();
    }

    /// <summary>Restarts the process now with a reset failure history (an administrator's restart; also ends a crash loop).</summary>
    public void Restart()
    {
        ISupervisedHostProcess? kill;
        lock (_lock)
        {
            if (_stopping)
            {
                return;
            }

            _failures.Clear();
            _restartIndex = 0;
            kill = DetachLocked();
            LaunchLocked();
        }

        kill?.Kill();
        kill?.Dispose();
    }

    /// <summary>Ends the process at once, with no history of failures; <see cref="Start"/> starts a new one.</summary>
    public void Halt()
    {
        ISupervisedHostProcess? kill;
        lock (_lock)
        {
            if (_stopping || _state == HostState.Stopped)
            {
                return;
            }

            _failures.Clear();
            _restartIndex = 0;
            _generation++;
            kill = DetachLocked();
            SetLocked(HostState.Stopped, "halted", string.Empty);
        }

        kill?.Kill();
        kill?.Dispose();
    }

    /// <summary>Stops the process for good: it has <paramref name="grace"/> to exit by itself (the caller asked it to), then it is killed.</summary>
    /// <param name="grace">The time the process has to exit by itself.</param>
    /// <param name="ct">Cancelling kills it at once.</param>
    /// <returns>A task completing when the process is gone.</returns>
    public async Task StopAsync(TimeSpan grace, CancellationToken ct)
    {
        ISupervisedHostProcess? process;
        lock (_lock)
        {
            _stopping = true;
            _timer?.Dispose();
            _liveness?.Dispose();
            _timer = _liveness = null;
            process = _process;
            _process = null;
            _generation++;
            if (_state != HostState.Stopped)
            {
                SetLocked(HostState.Stopping, "stopping", string.Empty);
            }
        }

        if (process is not null)
        {
            try
            {
                await process.Exited.WaitAsync(grace, _time, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                process.Kill();
            }

            process.Dispose();
        }

        lock (_lock)
        {
            SetLocked(HostState.Stopped, "stopped", string.Empty);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
    }

    private void LaunchLocked()
    {
        var generation = ++_generation;
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        _token = Encoding.UTF8.GetBytes(token);
        SetLocked(HostState.Starting, "starting", string.Empty);
        ISupervisedHostProcess process;
        try
        {
            process = _launcher.Launch(_start(token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            FailedLocked("startFailed", null, [ex.Message]);
            return;
        }

        _process = process;
        _timer = _time.CreateTimer(_ => Fail(generation, "readyTimeout"), null, _settings.ReadyTimeout, Timeout.InfiniteTimeSpan);
        _ = WatchExitAsync(process, generation);
    }

    private async Task WatchExitAsync(ISupervisedHostProcess process, int generation)
    {
        var code = await process.Exited.ConfigureAwait(false);
        lock (_lock)
        {
            if (generation != _generation || _state is not (HostState.Starting or HostState.Ready))
            {
                return;
            }

            var reason = process.ExitReason ?? "exited";
            FailedLocked(reason, code, process.StderrTail)?.Dispose();
        }
    }

    /// <summary>Records a failure and schedules the restart; returns the detached process for the caller to kill and dispose.</summary>
    private ISupervisedHostProcess? FailedLocked(string reason, int? exitCode, IReadOnlyList<string> stderr)
    {
        var now = _time.GetUtcNow();
        if (_state == HostState.Ready && now - _readyAt >= _stableRun)
        {
            _restartIndex = 0;
        }

        var detached = DetachLocked();
        Raise(HostState.Backoff, new HostTimelineEvent(now, "exited", reason) { ExitCode = exitCode, StderrTail = stderr });
        _failures.Enqueue(now);
        while (_failures.Count > 0 && now - _failures.Peek() > _settings.CrashLoopWindow)
        {
            _failures.Dequeue();
        }

        Interlocked.Increment(ref _restarts);
        TimeSpan delay;
        if (_failures.Count >= _settings.CrashLoopCount)
        {
            _failures.Clear();
            _restartIndex = 0;
            delay = _settings.CrashLoopCooldown;
            SetLocked(HostState.Faulted, "crashLoop", reason);
        }
        else
        {
            delay = _settings.RestartDelays[Math.Min(_restartIndex, _settings.RestartDelays.Count - 1)];
            _restartIndex++;
            SetLocked(HostState.Backoff, "restartScheduled", ((long)delay.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms");
        }

        var generation = _generation;
        _timer = _time.CreateTimer(_ => Relaunch(generation), null, delay, Timeout.InfiniteTimeSpan);
        return detached;
    }

    private void Relaunch(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation || _stopping || _state is not (HostState.Backoff or HostState.Faulted))
            {
                return;
            }

            _timer?.Dispose();
            _timer = null;
            LaunchLocked();
        }
    }

    private ISupervisedHostProcess? DetachLocked()
    {
        _timer?.Dispose();
        _liveness?.Dispose();
        _timer = _liveness = null;
        _token = null;
        var process = _process;
        _process = null;
        return process;
    }

    private void ArmLivenessLocked()
    {
        var generation = _generation;
        _liveness?.Dispose();
        _liveness = _time.CreateTimer(_ => Fail(generation, "hung"), null, _settings.LivenessTimeout, Timeout.InfiniteTimeSpan);
    }

    private void SetLocked(HostState state, string kind, string detail) => Raise(state, new HostTimelineEvent(_time.GetUtcNow(), kind, detail));

    private void Raise(HostState state, HostTimelineEvent timelineEvent)
    {
        _state = state;
        Changed?.Invoke(this, new SupervisorEventArgs(state, timelineEvent, _generation));
    }
}
