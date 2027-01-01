using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Grpc.Core;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// The node side of one script host session (SCR §4): one writer for node messages, correlation of deploy, undeploy and
/// invocation results, and the scripts deployed in this session. When the session ends, everything pending fails with
/// <c>scr.host.unavailable</c>.
/// </summary>
internal sealed class HostLink(int generation, IAsyncStreamWriter<NodeMessage> writer, TimeProvider time)
{
    private readonly Channel<NodeMessage> _out = Channel.CreateBounded<NodeMessage>(new BoundedChannelOptions(10_000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DeployResult>> _deploys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _undeploys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<InvocationResult>> _invocations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Guid> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, long> _deployed = new();
    private readonly Dictionary<(Guid Script, long Version), (ScriptDocument Document, DateTimeOffset? Until)> _versions = [];
    private long _next;
    private volatile bool _ended;

    /// <summary>Gets the supervisor generation of the host process.</summary>
    public int Generation { get; } = generation;

    /// <summary>Gets whether the session ended.</summary>
    public bool HasEnded => _ended;

    /// <summary>Gets the version of a script deployed in this session, or 0.</summary>
    public long DeployedVersion(Guid scriptId) => _deployed.TryGetValue(scriptId, out var version) ? version : 0;

    /// <summary>Records that a version runs in this session.</summary>
    public void MarkDeployed(Guid scriptId, long version)
    {
        _deployed[scriptId] = version;
        Retire(scriptId, version);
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

        var loaded = false;
        try
        {
            var result = await RequestAsync(script, ct).WaitAsync(timeout, time, ct).ConfigureAwait(false);
            loaded = result.Ok;
            return result;
        }
        finally
        {
            if (!loaded)
            {
                MarkFailed(script.ScriptId, script.Version);
            }
        }
    }

    private async Task<DeployResult> RequestAsync(ScriptDocument script, CancellationToken ct)
    {
        var id = NextId();
        var done = Pending(_deploys, id);
        var deploy = new Deploy
        {
            RequestId = id,
            ScriptId = script.ScriptId.ToString("D"),
            Version = script.Version,
            Entry = script.Entry,
            Limits = ToProto(script.Limits),
        };
        deploy.Modules.AddRange(script.Modules.Select(m => new ScriptModule { Specifier = m.Specifier, Code = m.Code, SourceMap = m.SourceMap }));
        await SendOrFailAsync(new NodeMessage { Deploy = deploy }, _deploys, id, ct).ConfigureAwait(false);
        return await done.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Removes a script from the host and waits for the acknowledgement.</summary>
    public async Task UndeployAsync(Guid scriptId, CancellationToken ct)
    {
        MarkUndeployed(scriptId);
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
        _running[id] = invocation.ScriptId;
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

    /// <summary>Whether an invocation of this script runs; the host may name any.</summary>
    public bool Runs(Guid scriptId, string invocationId) => _running.TryGetValue(invocationId, out var script) && script == scriptId;

    /// <summary>Completes what waits for a host message; returns <see langword="false"/> for messages the manager handles.</summary>
    public bool TryComplete(HostMessage message)
    {
        switch (message.BodyCase)
        {
            case HostMessage.BodyOneofCase.DeployResult:
                if (_deploys.TryRemove(message.DeployResult.RequestId, out var deploy))
                {
                    deploy.TrySetResult(message.DeployResult);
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
        var unavailable = new ScriptError { Code = ScriptErrors.HostUnavailable, Message = "The script host process ended." };
        foreach (var id in _deploys.Keys)
        {
            if (_deploys.TryRemove(id, out var done))
            {
                done.TrySetResult(new DeployResult { RequestId = id, Ok = false, Error = unavailable });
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
                done.TrySetResult(new InvocationResult { InvocationId = id, Ok = false, Error = unavailable });
            }
        }

        _deployed.Clear();
    }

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

    private string NextId() => Interlocked.Increment(ref _next).ToString(CultureInfo.InvariantCulture);
}
