using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using Watchpoint.Scripting.HostProtocol;
using Watchpoint.ScriptHost.Compiler;

namespace Watchpoint.ScriptHost.Isolates;

/// <summary>
/// One V8 isolate running one version of one script (SCR §5), on its own thread. Script code runs in <em>slices</em> (the top-level
/// code, a handler start, the continuation after an API result, a timer callback), each timed and guarded by a watchdog that
/// interrupts the isolate when the invocation's CPU budget is used up. The heap limit is enforced by V8 (sampled): a breach kills
/// the isolate (every running invocation fails with <c>scr.limit.heap</c>) while the host and other isolates go on.
/// </summary>
internal sealed class ScriptIsolate : IDisposable
{
    private const int MiB = 1024 * 1024;
    private const int MaxLogLength = 8 * 1024;
    private static readonly TimeSpan _minimumInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _heapSampleInterval = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan _heapStatusInterval = TimeSpan.FromSeconds(1);

    private readonly IIsolateOwner _owner;
    private readonly IHostOutbox _outbox;
    private readonly TimeProvider _time;
    private readonly IsolateThread _thread;
    private readonly Dictionary<string, Running> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (ITimer Timer, bool Repeat)> _timers = [];
    private readonly Lock _watch = new();
    private V8ScriptEngine? _engine;
    private ScriptObject? _runtime;
    private string? _current;
    private long _slice;
    private long _activeSlice;
    private long _interruptedSlice;
    private int _nextTimer;
    private long _nextCall;
    private long _lastHeapSample;
    private Action? _drained;
    private ITimer? _drainTimer;
    private volatile bool _dead;
    private int _runningCount;
    private long _heapBytes;

    public ScriptIsolate(string scriptId, long version, EffectiveLimits limits, IIsolateOwner owner, IHostOutbox outbox, TimeProvider time)
    {
        ScriptId = scriptId;
        Version = version;
        Limits = limits;
        _owner = owner;
        _outbox = outbox;
        _time = time;
        _thread = new IsolateThread($"script {scriptId} v{version}", ex => Die(new ScriptError { Code = ScriptErrorCodes.ScriptError, Message = ex.Message }));
    }

    public string ScriptId { get; }

    public long Version { get; }

    public EffectiveLimits Limits { get; }

    /// <summary>Gets whether the isolate died (heap limit, fatal error) or was disposed.</summary>
    public bool IsDead => _dead;

    /// <summary>Gets the invocations running (started, not ended).</summary>
    public int RunningCount => Volatile.Read(ref _runningCount);

    /// <summary>Gets the heap in use, sampled at most once a second after script code ran.</summary>
    public long HeapBytes => Interlocked.Read(ref _heapBytes);

    /// <summary>Gets the V8 version the host runs.</summary>
    public static string V8Version => typeof(V8ScriptEngine).Assembly.GetName().Version?.ToString() ?? "unknown";

    /// <summary>
    /// Creates the engine, locks it down and runs the top-level code of <paramref name="entry"/> (registrations) within the
    /// registration budget.
    /// </summary>
    /// <param name="entry">The entry module (normalized path).</param>
    /// <param name="modules">The script's modules and site libraries.</param>
    /// <returns>The outcome: the registered handlers, or the error.</returns>
    public Task<DeployResult> LoadAsync(string entry, IReadOnlyDictionary<string, string> modules) => _thread.RunAsync(() => Load(entry, modules));

    /// <summary>Starts an invocation (the runner checked the limits).</summary>
    public void Start(Invoke invoke)
    {
        Interlocked.Increment(ref _runningCount);
        if (!_thread.Post(() => Begin(invoke)))
        {
            Interlocked.Decrement(ref _runningCount);
            _owner.InvocationEnded(this, Failure(invoke.InvocationId, 0, 0, ScriptErrorCodes.Terminated, "The script isolate is gone."));
        }
    }

    /// <summary>Delivers the result of an API call.</summary>
    public void Resolve(ApiResult result) => _thread.Post(() => Settle(result));

    /// <summary>
    /// The isolate was replaced: running invocations may finish within <see cref="EffectiveLimits.Drain"/>, then they are
    /// terminated (<c>scr.script.terminated</c>); <see cref="IIsolateOwner.Drained"/> is called once.
    /// </summary>
    public void Drain() => _thread.Post(() =>
    {
        _drained = () => _owner.Drained(this);
        if (_running.Count == 0)
        {
            FinishDrain();
            return;
        }

        _drainTimer = _time.CreateTimer(_ => _thread.Post(TerminateAll), null, Limits.Drain, Timeout.InfiniteTimeSpan);
    });

    public void Dispose()
    {
        _thread.Post(() =>
        {
            _dead = true;
            ReleaseEngine();
        });
        _thread.Dispose();
    }

    // ---------------------------------------------------------------- bindings (isolate thread)

    internal string Call(string method, string args)
    {
        if (Encoding.UTF8.GetByteCount(args) > EffectiveLimits.MaxPayloadBytes)
        {
            return Refusal(ScriptErrorCodes.PayloadTooLarge, $"The arguments of {method} exceed {EffectiveLimits.MaxPayloadBytes} bytes.");
        }

        if (_pending.Count >= Limits.MaxPendingCalls)
        {
            return Refusal(ScriptErrorCodes.Pending, $"At most {Limits.MaxPendingCalls} API calls may be pending.");
        }

        var callId = string.Create(CultureInfo.InvariantCulture, $"{ScriptId}/{Version}/{++_nextCall}");
        _pending[callId] = _current ?? string.Empty;
        _owner.CallStarted(callId, this);
        _outbox.Send(new HostMessage
        {
            ApiCall = new ApiCall { CallId = callId, InvocationId = _current ?? string.Empty, ScriptId = ScriptId, Version = Version, Method = method, Args = args },
        });
        return callId;
    }

    internal void Done(string invocationId, bool ok, string result, string code, string message, string stack)
    {
        if (!_running.TryGetValue(invocationId, out var running))
        {
            return;
        }

        if (ok && Encoding.UTF8.GetByteCount(result) > EffectiveLimits.MaxPayloadBytes)
        {
            End(running, Error(ScriptErrorCodes.PayloadTooLarge, $"The handler result exceeds {EffectiveLimits.MaxPayloadBytes} bytes."));
            return;
        }

        End(running, ok ? null : new ScriptError { Code = code, Message = message, Stack = stack }, result);
    }

    internal void Log(int level, string message)
    {
        _outbox.Send(new HostMessage
        {
            Log = new LogEntry
            {
                ScriptId = ScriptId,
                InvocationId = _current ?? string.Empty,
                Level = level is >= 1 and <= 4 ? (LogLevel)level : LogLevel.Info,
                Message = message.Length > MaxLogLength ? message[..MaxLogLength] : message,
                AtUnixMs = _time.GetUtcNow().ToUnixTimeMilliseconds(),
            },
        });
    }

    internal string SetTimer(double milliseconds, bool repeat)
    {
        if (_timers.Count >= Limits.MaxTimers)
        {
            return Refusal(ScriptErrorCodes.Timers, $"At most {Limits.MaxTimers} timers may be active.");
        }

        var id = ++_nextTimer;
        var due = TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 0, int.MaxValue));
        var period = repeat ? (due < _minimumInterval ? _minimumInterval : due) : Timeout.InfiniteTimeSpan;
        var timer = _time.CreateTimer(_ => _thread.Post(() => Fire(id)), null, repeat ? period : due, period);
        _timers[id] = (timer, repeat);
        return id.ToString(CultureInfo.InvariantCulture);
    }

    internal void ClearTimer(int id)
    {
        if (_timers.Remove(id, out var timer))
        {
            timer.Timer.Dispose();
        }
    }

    internal void TimerFailed(int id, string code, string message, string stack) =>
        _outbox.Send(new HostMessage { TimerFired = new TimerFired { ScriptId = ScriptId, TimerId = (uint)id, Ok = false, Error = new ScriptError { Code = code, Message = message, Stack = stack } } });

    internal static string Crypto(string operation, string data, string key)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        return operation switch
        {
            "sha256" => Convert.ToHexStringLower(SHA256.HashData(bytes)),
            "hmac-sha256" => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), bytes)),
            _ => throw new ArgumentException($"Unknown operation {operation}.", nameof(operation)),
        };
    }

    // ---------------------------------------------------------------- isolate thread

    private DeployResult Load(string entry, IReadOnlyDictionary<string, string> modules)
    {
        var start = _time.GetTimestamp();
        var heapMb = (int)Math.Max(Limits.HeapBytes / MiB, 1);
        var constraints = new V8RuntimeConstraints
        {
            // The hard V8 limit (a breach ends the process) stays far above the sampled limit that terminates the isolate.
            MaxOldSpaceSize = Math.Max(heapMb * 4, heapMb + 256),
            MaxArrayBufferAllocation = (ulong)Limits.HeapBytes,
        };
        var engine = _engine = new V8ScriptEngine($"{ScriptId} v{Version}", constraints, V8ScriptEngineFlags.EnableTaskPromiseConversion | V8ScriptEngineFlags.DisableGlobalMembers)
        {
            AllowReflection = false,
            MaxRuntimeHeapSize = (UIntPtr)Limits.HeapBytes,
            RuntimeHeapSizeSampleInterval = _heapSampleInterval,
        };
        engine.DocumentSettings.AccessFlags = DocumentAccessFlags.None;
        var bootstrap = (ScriptObject)engine.Evaluate(new DocumentInfo("wp:bootstrap"), ModuleLoader.Resource("bootstrap.js"));
        var runtime = _runtime = (ScriptObject)bootstrap.Invoke(false, new ApiBindings(this));
        var api = runtime.GetProperty("api");
        var crypto = runtime.GetProperty("crypto");
        engine.DocumentSettings.Loader = new ModuleLoader(modules, name => name == "watchpoint" ? api : crypto);

        var entryInfo = new DocumentInfo(ModuleLoader.EntryName)
        {
            Category = ModuleCategory.Standard,
            ContextCallback = _ => new Dictionary<string, object> { ["wp"] = runtime },
        };
        var code = $"import * as m from {JsonSerializer.Serialize("./" + entry.TrimStart('.', '/'))}; import.meta.wp.finishLoading(m);";
        var (outcome, error) = RunSlice(null, Limits.Registration, () => engine.Evaluate(entryInfo, code));
        var elapsed = (uint)_time.GetElapsedTime(start).TotalMilliseconds;
        if (outcome != SliceOutcome.Ok)
        {
            return new DeployResult { Ok = false, Error = error, ElapsedMs = elapsed };
        }

        var result = new DeployResult { Ok = true, ElapsedMs = elapsed };
        var registrations = (ScriptObject)runtime.InvokeMethod("registrations");
        var count = Convert.ToInt32(registrations.GetProperty("length"), CultureInfo.InvariantCulture);
        for (var i = 0; i < count; i++)
        {
            result.Handlers.Add((string)registrations.GetProperty(i));
        }

        return result;
    }

    private void Begin(Invoke invoke)
    {
        var running = new Running(invoke.InvocationId, _time.GetTimestamp());
        _running[invoke.InvocationId] = running;
        if (_dead || _runtime is not { } runtime)
        {
            End(running, Error(ScriptErrorCodes.Terminated, "The script isolate is gone."));
            return;
        }

        Slice(running, () => runtime.InvokeMethod("invoke", invoke.HandlerId, invoke.Payload, invoke.InvocationId));
    }

    private void Settle(ApiResult result)
    {
        if (!_pending.Remove(result.CallId, out var invocationId))
        {
            return;
        }

        _owner.CallEnded(result.CallId);
        if (_dead || _runtime is not { } runtime)
        {
            return;
        }

        var ok = result.Ok;
        var error = result.Error ?? new ScriptError();
        if (ok && Encoding.UTF8.GetByteCount(result.Result) > EffectiveLimits.MaxPayloadBytes)
        {
            ok = false;
            error = Error(ScriptErrorCodes.PayloadTooLarge, $"The API result exceeds {EffectiveLimits.MaxPayloadBytes} bytes.");
        }

        void Body() => runtime.InvokeMethod("resolve", result.CallId, ok, ok ? result.Result : string.Empty, error.Code, error.Message, error.Details);
        if (_running.TryGetValue(invocationId, out var running))
        {
            Slice(running, Body);
        }
        else
        {
            // The call of the top-level code, a timer or an invocation already ended: its continuation still runs, on a fresh budget.
            RunSlice(null, Limits.CpuPerInvocation, Body);
        }
    }

    private void Fire(int id)
    {
        if (_dead || _runtime is not { } runtime || !_timers.TryGetValue(id, out var timer))
        {
            return;
        }

        if (!timer.Repeat)
        {
            _timers.Remove(id);
            timer.Timer.Dispose();
        }

        var start = _time.GetTimestamp();
        var (outcome, error) = RunSlice(null, Limits.CpuPerInvocation, () => runtime.InvokeMethod("fire", id, !timer.Repeat));
        if (outcome == SliceOutcome.Dead)
        {
            return;
        }

        _outbox.Send(new HostMessage
        {
            TimerFired = new TimerFired
            {
                ScriptId = ScriptId,
                TimerId = (uint)id,
                Ok = outcome == SliceOutcome.Ok,
                Error = outcome == SliceOutcome.Ok ? null : error,
                CpuMs = (uint)_time.GetElapsedTime(start).TotalMilliseconds,
            },
        });
    }

    /// <summary>Runs a slice of an invocation on its remaining CPU budget; ends the invocation when the slice breaks a limit.</summary>
    private void Slice(Running running, Action body)
    {
        var budget = Limits.CpuPerInvocation - running.Cpu;
        if (budget <= TimeSpan.Zero)
        {
            End(running, Error(ScriptErrorCodes.Cpu, $"The invocation used more than {Limits.CpuPerInvocation.TotalMilliseconds} ms of CPU."));
            return;
        }

        var (outcome, error) = RunSlice(running.Id, budget, body, running);
        if (outcome is SliceOutcome.Cpu or SliceOutcome.Error && !running.Ended)
        {
            End(running, error);
        }
    }

    /// <summary>Runs script code under the watchdog and charges the time used.</summary>
    private (SliceOutcome Outcome, ScriptError? Error) RunSlice(string? invocationId, TimeSpan budget, Action body, Running? running = null)
    {
        if (_dead || _engine is not { } engine)
        {
            return (SliceOutcome.Dead, Error(ScriptErrorCodes.Terminated, "The script isolate is gone."));
        }

        long slice;
        lock (_watch)
        {
            slice = _activeSlice = ++_slice;
        }

        _current = invocationId;
        var start = _time.GetTimestamp();
        var watchdog = _time.CreateTimer(_ => Interrupt(slice), null, budget, Timeout.InfiniteTimeSpan);
        var outcome = (SliceOutcome.Ok, (ScriptError?)null);
        try
        {
            body();
        }
        catch (ScriptInterruptedException) when (Interlocked.Read(ref _interruptedSlice) == slice)
        {
            outcome = (SliceOutcome.Cpu, Error(ScriptErrorCodes.Cpu, $"The script ran more than {budget.TotalMilliseconds:0} ms of CPU without yielding."));
        }
        catch (ScriptInterruptedException ex)
        {
            // Not the watchdog: V8 interrupted the isolate for its heap limit.
            outcome = (SliceOutcome.Dead, null);
            Die(Fatal(ex.Message));
        }
        catch (ScriptEngineException ex) when (ex.IsFatal)
        {
            outcome = (SliceOutcome.Dead, null);
            Die(Fatal(ex.Message));
        }
        catch (ScriptEngineException ex)
        {
            outcome = (SliceOutcome.Error, FromException(ex));
        }
        finally
        {
            watchdog.Dispose();
            lock (_watch)
            {
                _activeSlice = 0;
            }

            if (Interlocked.Read(ref _interruptedSlice) == slice && outcome.Item1 == SliceOutcome.Ok && !_dead)
            {
                // The watchdog fired as the slice ended: the interrupt must not hit the next slice.
                engine.CancelInterrupt();
            }

            _current = null;
            var used = _time.GetElapsedTime(start);
            if (running is not null)
            {
                running.Cpu += used;
            }

            _owner.SliceUsed(used);
            SampleHeap(engine);
        }

        return outcome;
    }

    private void Interrupt(long slice)
    {
        lock (_watch)
        {
            if (_activeSlice != slice || _engine is not { } engine)
            {
                return;
            }

            Interlocked.Exchange(ref _interruptedSlice, slice);
            engine.Interrupt();
        }
    }

    private void SampleHeap(V8ScriptEngine engine)
    {
        var now = _time.GetTimestamp();
        if (_dead || (_lastHeapSample != 0 && _time.GetElapsedTime(_lastHeapSample, now) < _heapStatusInterval))
        {
            return;
        }

        _lastHeapSample = now;
        try
        {
            Interlocked.Exchange(ref _heapBytes, (long)engine.GetRuntimeHeapInfo().UsedHeapSize);
        }
        catch (ScriptEngineException)
        {
            // The isolate is gone; the next status reports it without heap.
        }
    }

    private void End(Running running, ScriptError? error, string result = "")
    {
        if (running.Ended)
        {
            return;
        }

        running.Ended = true;
        _running.Remove(running.Id);
        Interlocked.Decrement(ref _runningCount);
        var duration = (uint)_time.GetElapsedTime(running.Started).TotalMilliseconds;
        var message = error is null
            ? new InvocationResult { InvocationId = running.Id, Ok = true, Result = result, CpuMs = (uint)running.Cpu.TotalMilliseconds, DurationMs = duration, Version = Version }
            : Failure(running.Id, (uint)running.Cpu.TotalMilliseconds, duration, error.Code, error.Message, error.Stack);
        _owner.InvocationEnded(this, message);
        if (_drained is not null && _running.Count == 0)
        {
            FinishDrain();
        }
    }

    private InvocationResult Failure(string invocationId, uint cpu, uint duration, string code, string message, string stack = "") =>
        new() { InvocationId = invocationId, Ok = false, Error = new ScriptError { Code = code, Message = message, Stack = stack }, CpuMs = cpu, DurationMs = duration, Version = Version };

    private void TerminateAll()
    {
        foreach (var running in _running.Values.ToList())
        {
            End(running, Error(ScriptErrorCodes.Terminated, "A new version of the script replaced this one and the invocation did not finish in time."));
        }

        FinishDrain();
    }

    private void FinishDrain()
    {
        var drained = _drained;
        _drained = null;
        _drainTimer?.Dispose();
        _drainTimer = null;
        drained?.Invoke();
    }

    private void Die(ScriptError error)
    {
        if (_dead)
        {
            return;
        }

        _dead = true;
        foreach (var running in _running.Values.ToList())
        {
            End(running, error.Clone());
        }

        foreach (var callId in _pending.Keys)
        {
            _owner.CallEnded(callId);
        }

        _pending.Clear();

        // The pool forgets the isolate before anyone hears of the fault: the node deploys the script again on that message.
        _owner.Faulted(this, error);
        _outbox.Send(new HostMessage { Fault = new ScriptFault { ScriptId = ScriptId, Version = Version, Error = error } });
        _thread.Post(ReleaseEngine);
    }

    private void ReleaseEngine()
    {
        foreach (var (timer, _) in _timers.Values)
        {
            timer.Dispose();
        }

        _timers.Clear();
        _drainTimer?.Dispose();
        _runtime = null;
        lock (_watch)
        {
            _engine?.Dispose();
            _engine = null;
        }
    }

    private static ScriptError FromException(ScriptEngineException ex)
    {
        var code = ex.InnerException is ScriptModuleException module ? module.Code : ScriptErrorCodes.ScriptError;
        if (code == ScriptErrorCodes.ScriptError && ex.Message.Contains(ModuleLoader.NotAllowed, StringComparison.Ordinal))
        {
            code = ModuleLoader.NotAllowed;
        }

        return new ScriptError { Code = code, Message = ex.Message, Stack = ex.ErrorDetails ?? string.Empty };
    }

    private ScriptError Fatal(string message) => message.Contains("memory", StringComparison.OrdinalIgnoreCase) || message.Contains("heap", StringComparison.OrdinalIgnoreCase)
        ? Error(ScriptErrorCodes.Heap, $"The script used more than {Limits.HeapBytes / MiB} MB of heap.")
        : Error(ScriptErrorCodes.ScriptError, message);

    private static ScriptError Error(string code, string message) => new() { Code = code, Message = message };

    private static string Refusal(string code, string message) => "!" + code + " " + message;

    private enum SliceOutcome
    {
        Ok,
        Cpu,
        Error,
        Dead,
    }

    private sealed class Running(string id, long started)
    {
        public string Id { get; } = id;

        public long Started { get; } = started;

        public TimeSpan Cpu { get; set; }

        public bool Ended { get; set; }
    }
}
