using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.ScriptHost.Isolates;

/// <summary>
/// One script in the host (SCR §5–§6): its active isolate, the isolates of replaced versions still draining, and its invocation
/// queue. At most <see cref="EffectiveLimits.MaxConcurrent"/> invocations run at once (async handlers interleave on the isolate's
/// thread); further ones wait in the queue (at most <see cref="EffectiveLimits.MaxQueued"/>, then dropped and counted), and the
/// queue also waits while the script's CPU share over the last minute is used up.
/// </summary>
internal sealed class ScriptRunner(string scriptId, IsolatePool pool, IHostOutbox outbox, TimeProvider time) : IIsolateOwner, IDisposable
{
    private readonly Lock _lock = new();
    private readonly Queue<Invoke> _queue = new();
    private readonly List<ScriptIsolate> _draining = [];
    private ScriptIsolate? _active;
    private CpuShareMeter? _share;
    private EffectiveLimits _limits = new();
    private int _running;
    private long _dropped;
    private ITimer? _shareRetry;
    private bool _retired;

    public string ScriptId { get; } = scriptId;

    /// <summary>Gets the deployed (active) version, or 0.</summary>
    public long Version
    {
        get
        {
            lock (_lock)
            {
                return _active?.Version ?? 0;
            }
        }
    }

    /// <summary>Gets the active isolate.</summary>
    public ScriptIsolate? Active
    {
        get
        {
            lock (_lock)
            {
                return _active;
            }
        }
    }

    /// <summary>Gets the number of replaced isolates still draining.</summary>
    public int Draining
    {
        get
        {
            lock (_lock)
            {
                return _draining.Count;
            }
        }
    }

    /// <summary>Gets the invocations waiting in the queue.</summary>
    public int Queued
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>Gets the invocations dropped because the queue was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>
    /// Loads a version into a fresh isolate; when its top-level code succeeds, switches to it atomically (new invocations go to it)
    /// and drains the previous one. A failed version is disposed and the previous one stays active.
    /// </summary>
    public async Task<DeployResult> DeployAsync(Deploy deploy)
    {
        var limits = EffectiveLimits.From(deploy.Limits);
        var isolate = new ScriptIsolate(ScriptId, deploy.Version, limits, this, outbox, time);
        DeployResult result;
        try
        {
            result = await isolate.LoadAsync(deploy.Entry, deploy.Modules.ToDictionary(m => m.Specifier, m => m.Code, StringComparer.Ordinal)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Microsoft.ClearScript.ScriptEngineException or InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            result = new DeployResult { Ok = false, Error = new ScriptError { Code = ScriptErrorCodes.ScriptError, Message = ex.Message } };
        }

        if (!result.Ok)
        {
            isolate.Dispose();
            return result;
        }

        ScriptIsolate? previous;
        lock (_lock)
        {
            if (_retired)
            {
                previous = null;
                isolate.Dispose();
                return result;
            }

            previous = _active;
            _active = isolate;
            _limits = limits;
            _share ??= new CpuShareMeter(limits.ShareWindow, limits.CpuSharePercent);
            if (previous is not null)
            {
                _draining.Add(previous);
            }
        }

        previous?.Drain();
        Pump();
        return result;
    }

    /// <summary>Queues an invocation; drops it when the queue is full (<c>scr.limit.queue</c>).</summary>
    public void Enqueue(Invoke invoke)
    {
        lock (_lock)
        {
            if (_queue.Count >= _limits.MaxQueued)
            {
                Interlocked.Increment(ref _dropped);
                outbox.Send(new HostMessage
                {
                    InvocationResult = new InvocationResult
                    {
                        InvocationId = invoke.InvocationId,
                        Ok = false,
                        Error = new ScriptError { Code = ScriptErrorCodes.Queue, Message = $"The queue of the script is full ({_limits.MaxQueued} invocations)." },
                        Version = _active?.Version ?? 0,
                    },
                });
                return;
            }

            _queue.Enqueue(invoke);
        }

        Pump();
    }

    /// <summary>The script was undeployed: the active isolate drains, nothing new starts.</summary>
    public void Retire()
    {
        ScriptIsolate? active;
        List<Invoke> queued;
        lock (_lock)
        {
            _retired = true;
            active = _active;
            _active = null;
            if (active is not null)
            {
                _draining.Add(active);
            }

            queued = [.. _queue];
            _queue.Clear();
            _shareRetry?.Dispose();
        }

        foreach (var invoke in queued)
        {
            outbox.Send(new HostMessage
            {
                InvocationResult = new InvocationResult
                {
                    InvocationId = invoke.InvocationId,
                    Ok = false,
                    Error = new ScriptError { Code = ScriptErrorCodes.NotDeployed, Message = "The script was undeployed." },
                },
            });
        }

        active?.Drain();
    }

    public ScriptStatus Status()
    {
        lock (_lock)
        {
            return new ScriptStatus
            {
                ScriptId = ScriptId,
                Version = _active?.Version ?? 0,
                HeapBytes = (ulong)(_active?.HeapBytes ?? 0),
                QueueDepth = (uint)_queue.Count,
                Running = (uint)_running,
                Dropped = (ulong)Interlocked.Read(ref _dropped),
            };
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _retired = true;
            _shareRetry?.Dispose();
            _active?.Dispose();
            _active = null;
            foreach (var isolate in _draining)
            {
                isolate.Dispose();
            }

            _draining.Clear();
        }
    }

    // ---------------------------------------------------------------- IIsolateOwner (isolate threads)

    void IIsolateOwner.CallStarted(string callId, ScriptIsolate isolate) => pool.CallStarted(callId, isolate);

    void IIsolateOwner.CallEnded(string callId) => pool.CallEnded(callId);

    void IIsolateOwner.InvocationEnded(ScriptIsolate isolate, InvocationResult result)
    {
        lock (_lock)
        {
            _running--;
        }

        outbox.Send(new HostMessage { InvocationResult = result });
        Pump();
    }

    void IIsolateOwner.Faulted(ScriptIsolate isolate, ScriptError error)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_active, isolate))
            {
                // The node deploys the script again (SCR §5: heap breach → isolate terminated, script restarted).
                _active = null;
            }

            _draining.Remove(isolate);
        }

        isolate.Dispose();
    }

    void IIsolateOwner.SliceUsed(TimeSpan used) => _share?.Record(time.GetUtcNow(), used);

    void IIsolateOwner.Drained(ScriptIsolate isolate)
    {
        lock (_lock)
        {
            _draining.Remove(isolate);
        }

        isolate.Dispose();
    }

    private void Pump()
    {
        List<(ScriptIsolate Isolate, Invoke Invoke)> start = [];
        lock (_lock)
        {
            while (_queue.Count > 0 && _running < _limits.MaxConcurrent && _active is { IsDead: false } active)
            {
                var now = time.GetUtcNow();
                if (_share is { } share && share.Exceeded(now))
                {
                    _shareRetry?.Dispose();
                    // Checked again when the share is expected back, at least every second.
                    var wait = share.AvailableAt(now) - now;
                    wait = wait < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : wait > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
                    _shareRetry = time.CreateTimer(_ => Pump(), null, wait, Timeout.InfiniteTimeSpan);
                    break;
                }

                _running++;
                start.Add((active, _queue.Dequeue()));
            }
        }

        foreach (var (isolate, invoke) in start)
        {
            isolate.Start(invoke);
        }
    }
}
