using System.Collections.Concurrent;
using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.ScriptHost.Isolates;

/// <summary>
/// The scripts of the host (SCR §5–§6): one runner per script, each with its active isolate (the deployed version) and the
/// isolates of replaced versions still draining. Routes node messages to them. Thread-safe.
/// </summary>
internal sealed class IsolatePool(IHostOutbox outbox, TimeProvider time) : IDisposable
{
    private readonly ConcurrentDictionary<string, ScriptRunner> _runners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ScriptIsolate> _calls = new(StringComparer.Ordinal);

    /// <summary>Gets the runner of a script, if deployed.</summary>
    public ScriptRunner? this[string scriptId] => _runners.TryGetValue(scriptId, out var runner) ? runner : null;

    /// <summary>Deploys a version into a fresh isolate and switches to it once its top-level code succeeded (SCR §6).</summary>
    public async Task DeployAsync(Deploy deploy)
    {
        ArgumentNullException.ThrowIfNull(deploy);
        var runner = _runners.GetOrAdd(deploy.ScriptId, id => new ScriptRunner(id, this, outbox, time));
        var result = await runner.DeployAsync(deploy).ConfigureAwait(false);
        result.RequestId = deploy.RequestId;
        outbox.Send(new HostMessage { DeployResult = result });
    }

    /// <summary>Removes a script: its isolate drains (running invocations may finish), then it is disposed.</summary>
    public void Undeploy(Undeploy undeploy)
    {
        ArgumentNullException.ThrowIfNull(undeploy);
        if (_runners.TryRemove(undeploy.ScriptId, out var runner))
        {
            runner.Retire();
        }

        outbox.Send(new HostMessage { UndeployResult = new UndeployResult { RequestId = undeploy.RequestId } });
    }

    /// <summary>Queues an invocation of a deployed script.</summary>
    public void Invoke(Invoke invoke)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (!_runners.TryGetValue(invoke.ScriptId, out var runner))
        {
            outbox.Send(new HostMessage
            {
                InvocationResult = new InvocationResult
                {
                    InvocationId = invoke.InvocationId,
                    Ok = false,
                    Error = new ScriptError { Code = ScriptErrorCodes.NotDeployed, Message = $"Script {invoke.ScriptId} is not deployed." },
                },
            });
            return;
        }

        runner.Enqueue(invoke);
    }

    /// <summary>Delivers an API result to the isolate that made the call.</summary>
    public void Resolve(ApiResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_calls.TryRemove(result.CallId, out var isolate))
        {
            isolate.Resolve(result);
        }
    }

    /// <summary>The status of every script (SCR §4 <c>Status</c>).</summary>
    public IEnumerable<ScriptStatus> Status() => _runners.Values.Select(r => r.Status());

    public void Dispose()
    {
        foreach (var runner in _runners.Values)
        {
            runner.Dispose();
        }

        _runners.Clear();
    }

    internal void CallStarted(string callId, ScriptIsolate isolate) => _calls[callId] = isolate;

    internal void CallEnded(string callId) => _calls.TryRemove(callId, out _);
}
