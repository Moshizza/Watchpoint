using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Grpc.Core;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// The node side of one script host session (SCR §4): one writer for node messages, correlation of deploy, undeploy and
/// invocation results, and the scripts deployed in this session. When the session ends, everything pending fails with
/// <c>scr.host.unavailable</c>.
/// </summary>
internal sealed class HostLink(int generation, IAsyncStreamWriter<NodeMessage> writer, TimeProvider time, CancellationToken session = default)
{
    private readonly Channel<NodeMessage> _out = Channel.CreateBounded<NodeMessage>(new BoundedChannelOptions(10_000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly ConcurrentDictionary<string, Loading> _deploys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _undeploys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<InvocationResult>> _invocations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Guid Script, ScriptRun Run)> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, (int Depth, long At)> _deepest = new();
    private readonly ConcurrentDictionary<Guid, long> _deployed = new();
    private readonly ConcurrentDictionary<Guid, bool> _strays = new();
    private readonly Dictionary<(Guid Script, long Version), (ScriptDocument Document, DateTimeOffset? Until)> _versions = [];
    private long _next;
    private volatile bool _ended;

    /// <summary>Gets the supervisor generation of the host process.</summary>
    public int Generation { get; } = generation;

    /// <summary>Gets the token that ends the session, and with it every call it asked for.</summary>
    public CancellationToken Session { get; } = session;

    /// <summary>Gets or sets what is done when the host runs a version that the node gave up (<see cref="HasStray"/>).</summary>
    public Action<Guid>? Strayed { get; set; }

    /// <summary>Gets whether the session ended.</summary>
    public bool HasEnded => _ended;

    /// <summary>Gets the version of a script deployed in this session, or 0.</summary>
    public long DeployedVersion(Guid scriptId) => _deployed.TryGetValue(scriptId, out var version) ? version : 0;

    /// <summary>Whether the host runs a version of a script that nobody waited for any longer.</summary>
    public bool HasStray(Guid scriptId) => _strays.ContainsKey(scriptId);

    /// <summary>Takes an answer about a version, in the order of the host: that of the last one that loaded says what runs.</summary>
    private void Answered(Loading loading, DeployResult result)
    {
        var id = loading.Script.ScriptId;
        void Note()
        {
            if (result.Ok)
            {
                _strays.TryRemove(id, out _);
                _deployed[id] = loading.Script.Version;
                Retire(id, loading.Script.Version);
            }
        }

        if (!loading.Answer(result, Note) && result.Ok)
        {
            Stray(id);
        }
    }

    private void Stray(Guid scriptId)
    {
        _strays[scriptId] = true;
        MarkUndeployed(scriptId);
        Strayed?.Invoke(scriptId);
    }

    /// <summary>A version that did not load makes no calls.</summary>
    private void MarkFailed(Guid scriptId, long version)
    {
        if (DeployedVersion(scriptId) != version)
        {
            lock (_versions)
            {
                _versions.Remove((scriptId, version));
            }
        }
    }

    /// <summary>Records that a script no longer runs in this session.</summary>
    public void MarkUndeployed(Guid scriptId) => _deployed.TryRemove(scriptId, out _);

    /// <summary>A version whose code may run in the host now: loading, active, or finishing its last invocations. Calls act as the identity of that version.</summary>
    public ScriptDocument? Running(Guid scriptId, long version)
    {
        lock (_versions)
        {
            return _versions.TryGetValue((scriptId, version), out var found) && !(found.Until <= time.GetUtcNow()) ? found.Document : null;
        }
    }

    /// <summary>Answers no more calls of a script: it was removed.</summary>
    public void Forget(Guid scriptId)
    {
        lock (_versions)
        {
            foreach (var key in _versions.Keys.Where(k => k.Script == scriptId).ToList())
            {
                _versions.Remove(key);
            }
        }
    }

    /// <summary>Writes node messages, in order, until the session ends.</summary>
    public async Task RunWriterAsync(CancellationToken ct)
    {
        await foreach (var message in _out.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await writer.WriteAsync(message, ct).ConfigureAwait(false);
        }
    }

    public ValueTask SendAsync(NodeMessage message, CancellationToken ct) =>
        _ended ? ValueTask.CompletedTask : WriteAsync(message, ct);

    /// <summary>Deploys a version and waits for the host's answer. Its calls are answered from now on, and no more when it did not load or nobody waits for it any longer.</summary>
    public async Task<DeployResult> DeployAsync(ScriptDocument script, TimeSpan timeout, CancellationToken ct)
    {
        // From here on, because the code outside of functions may make calls already.
        lock (_versions)
        {
            _versions[(script.ScriptId, script.Version)] = (script, null);
        }

        var id = NextId();
        var loading = _deploys[id] = new Loading(script);
        var loaded = false;
        try
        {
            var result = await RequestAsync(id, loading, ct).WaitAsync(timeout, time, ct).ConfigureAwait(false);
            loaded = result.Ok;
            return result;
        }
        finally
        {
            if (!loaded)
            {
                if (loading.GiveUp() is { Ok: true })
                {
                    Stray(script.ScriptId);
                }

                MarkFailed(script.ScriptId, script.Version);
            }
        }
    }

    private async Task<DeployResult> RequestAsync(string id, Loading loading, CancellationToken ct)
    {
        var script = loading.Script;
        var deploy = new Deploy
        {
            RequestId = id,
            ScriptId = script.ScriptId.ToString("D"),
            Version = script.Version,
            Entry = script.Entry,
            Limits = ToProto(script.Limits),
        };
        deploy.Modules.AddRange(script.Modules.Select(m => new ScriptModule { Specifier = m.Specifier, Code = m.Code, SourceMap = m.SourceMap }));
        await SendAsync(new NodeMessage { Deploy = deploy }, ct).ConfigureAwait(false);
        if (_ended && _deploys.TryRemove(id, out _))
        {
            loading.Answer(Unavailable(id));
        }

        return await loading.Done.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Removes a script from the host and waits for the acknowledgement.</summary>
    public async Task UndeployAsync(Guid scriptId, CancellationToken ct)
    {
        MarkUndeployed(scriptId);
        _strays.TryRemove(scriptId, out _);
        Retire(scriptId, 0);
        var id = NextId();
        var done = Pending(_undeploys, id);
        await SendOrFailAsync(new NodeMessage { Undeploy = new Undeploy { RequestId = id, ScriptId = scriptId.ToString("D") } }, _undeploys, id, ct).ConfigureAwait(false);
        await done.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Invokes a handler and waits for its result (the host answers every invocation, also refusals).</summary>
    public async Task<InvocationResult> InvokeAsync(ScriptInvocation invocation, CancellationToken ct)
    {
        var id = NextId();
        var done = Pending(_invocations, id);
        _running[id] = (invocation.ScriptId, new ScriptRun(ScriptRunId.New(), invocation.Depth));
        _deepest.AddOrUpdate(invocation.ScriptId, _ => (invocation.Depth, time.GetTimestamp()), (_, known) => known.Depth > invocation.Depth && IsRecent(known.At) ? known : (invocation.Depth, time.GetTimestamp()));
        try
        {
            await SendOrFailAsync(
                new NodeMessage
                {
                    Invoke = new Invoke { InvocationId = id, ScriptId = invocation.ScriptId.ToString("D"), HandlerId = invocation.HandlerId, Payload = invocation.Payload },
                },
                _invocations,
                id,
                ct).ConfigureAwait(false);
            return await done.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _running.TryRemove(id, out _);
        }
    }

    /// <summary>The run of an invocation, when it is one of this script and goes on; the host may name any.</summary>
    public ScriptRun? RunOf(Guid scriptId, string invocationId) => _running.TryGetValue(invocationId, out var running) && running.Script == scriptId ? running.Run : null;

    /// <summary>
    /// How many runs of scripts led to what a script does outside of a run, in a timer for instance: as many as to the deepest of its runs that began in the last
    /// minute. Two scripts that start each other with a timer in between are counted like this too (SCR §8).
    /// </summary>
    public int DepthOf(Guid scriptId) => _deepest.TryGetValue(scriptId, out var known) && IsRecent(known.At) ? known.Depth : 1;

    private bool IsRecent(long at) => time.GetElapsedTime(at) < TimeSpan.FromMinutes(1);

    /// <summary>Completes what waits for a host message; returns <see langword="false"/> for messages the manager handles.</summary>
    public bool TryComplete(HostMessage message)
    {
        switch (message.BodyCase)
        {
            case HostMessage.BodyOneofCase.DeployResult:
                if (_deploys.TryRemove(message.DeployResult.RequestId, out var deploy))
                {
                    Answered(deploy, message.DeployResult);
                }

                return true;
            case HostMessage.BodyOneofCase.UndeployResult:
                if (_undeploys.TryRemove(message.UndeployResult.RequestId, out var undeploy))
                {
                    undeploy.TrySetResult(true);
                }

                return true;
            case HostMessage.BodyOneofCase.InvocationResult:
                if (_invocations.TryRemove(message.InvocationResult.InvocationId, out var invocation))
                {
                    invocation.TrySetResult(message.InvocationResult);
                }

                return true;
            default:
                return false;
        }
    }

    /// <summary>Ends the session: everything pending fails as unavailable.</summary>
    public void End()
    {
        _ended = true;
        _out.Writer.TryComplete();
        foreach (var id in _deploys.Keys)
        {
            if (_deploys.TryRemove(id, out var done))
            {
                done.Answer(Unavailable(id));
            }
        }

        foreach (var id in _undeploys.Keys)
        {
            if (_undeploys.TryRemove(id, out var done))
            {
                done.TrySetResult(true);
            }
        }

        foreach (var id in _invocations.Keys)
        {
            if (_invocations.TryRemove(id, out var done))
            {
                done.TrySetResult(new InvocationResult { InvocationId = id, Ok = false, Error = Ended() });
            }
        }

        _deployed.Clear();
        _strays.Clear();
    }

    private static DeployResult Unavailable(string id) => new() { RequestId = id, Ok = false, Error = Ended() };

    private static ScriptError Ended() => new() { Code = ScriptErrors.HostUnavailable, Message = "The script host process ended." };

    internal static HostProtocol.ScriptLimits ToProto(Contracts.ScriptLimits limits) => new()
    {
        HeapBytes = (ulong)limits.HeapBytes,
        CpuPerInvocationMs = (uint)limits.CpuPerInvocation.TotalMilliseconds,
        CpuSharePercent = (uint)limits.CpuSharePercent,
        MaxConcurrent = (uint)limits.MaxConcurrent,
        MaxQueued = (uint)limits.MaxQueued,
        MaxTimers = (uint)limits.MaxTimers,
        MaxPendingCalls = (uint)limits.MaxPendingCalls,
        RegistrationMs = (uint)limits.Registration.TotalMilliseconds,
        DrainMs = (uint)limits.Drain.TotalMilliseconds,
    };

    /// <summary>The other versions may finish what they run, as long as the host lets them (SCR §6).</summary>
    private void Retire(Guid scriptId, long active)
    {
        lock (_versions)
        {
            var now = time.GetUtcNow();
            foreach (var (key, (document, until)) in _versions.Where(v => v.Key.Script == scriptId && v.Key.Version != active).ToList())
            {
                if (until <= now)
                {
                    _versions.Remove(key);
                }
                else
                {
                    _versions[key] = (document, until ?? now + document.Limits.Drain);
                }
            }
        }
    }

    private async ValueTask WriteAsync(NodeMessage message, CancellationToken ct)
    {
        try
        {
            await _out.Writer.WriteAsync(message, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            // The session ended; End() fails what waits.
        }
    }

    private async ValueTask SendOrFailAsync<T>(NodeMessage message, ConcurrentDictionary<string, TaskCompletionSource<T>> pending, string id, CancellationToken ct)
    {
        await SendAsync(message, ct).ConfigureAwait(false);
        if (_ended && pending.TryRemove(id, out var done))
        {
            // Ended before (or while) the message was queued.
            done.TrySetCanceled(CancellationToken.None);
        }
    }

    private static TaskCompletionSource<T> Pending<T>(ConcurrentDictionary<string, TaskCompletionSource<T>> pending, string id)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = done;
        return done;
    }

    /// <summary>A version that loads in the host, until the host answers or nobody waits for it any longer.</summary>
    private sealed class Loading(ScriptDocument script)
    {
        private readonly TaskCompletionSource<DeployResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DeployResult? _answer;
        private bool _givenUp;

        public ScriptDocument Script { get; } = script;

        public Task<DeployResult> Done => _done.Task;

        /// <summary>Gives the answer of the host; <see langword="false"/> when it comes too late. Whoever waits hears it after the node has noted it: a call that follows at once must find the version.</summary>
        public bool Answer(DeployResult result, Action? note = null)
        {
            lock (_done)
            {
                if (_givenUp)
                {
                    return false;
                }

                _answer = result;
                note?.Invoke();
                _done.TrySetResult(result);
                return true;
            }
        }

        /// <summary>Waits no longer; returns the answer when it has come already.</summary>
        public DeployResult? GiveUp()
        {
            lock (_done)
            {
                _givenUp = true;
                return _answer;
            }
        }
    }

    private string NextId() => Interlocked.Increment(ref _next).ToString(CultureInfo.InvariantCulture);
}
