extern alias scripthost;

using System.Collections.Concurrent;
using scripthost::Watchpoint.Scripting.HostProtocol;
using scripthost::Watchpoint.ScriptHost.Isolates;

namespace Watchpoint.Scripting.Tests.HostSide;

/// <summary>
/// Drives an <see cref="IsolatePool"/> of the script host with real V8 isolates, without the link: captures what the host sends
/// and answers API calls with <see cref="Api"/>.
/// </summary>
internal sealed class PoolHarness : IHostOutbox, IDisposable
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<InvocationResult>> _invocations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DeployResult>> _deploys = new(StringComparer.Ordinal);
    private int _next;

    public PoolHarness(TimeProvider? time = null)
    {
        Pool = new IsolatePool(this, time ?? TimeProvider.System);
    }

    public IsolatePool Pool { get; }

    /// <summary>Gets or sets the answer to API calls (null: left pending).</summary>
    public Func<ApiCall, ApiResult?> Api { get; set; } = call => new ApiResult { CallId = call.CallId, Ok = true, Result = "null" };

    /// <summary>Gets or sets what runs when the host sends a message, on the sending thread.</summary>
    public Action<HostMessage>? Sending { get; set; }

    public ConcurrentQueue<HostMessage> Messages { get; } = new();

    public IEnumerable<LogEntry> Logs => Messages.Where(m => m.BodyCase == HostMessage.BodyOneofCase.Log).Select(m => m.Log);

    public IEnumerable<ScriptFault> Faults => Messages.Where(m => m.BodyCase == HostMessage.BodyOneofCase.Fault).Select(m => m.Fault);

    public IEnumerable<ApiCall> Calls => Messages.Where(m => m.BodyCase == HostMessage.BodyOneofCase.ApiCall).Select(m => m.ApiCall);

    public IEnumerable<TimerFired> Timers => Messages.Where(m => m.BodyCase == HostMessage.BodyOneofCase.TimerFired).Select(m => m.TimerFired);

    public void Send(HostMessage message)
    {
        Sending?.Invoke(message);
        Messages.Enqueue(message);
        switch (message.BodyCase)
        {
            case HostMessage.BodyOneofCase.InvocationResult:
                Result(message.InvocationResult.InvocationId).TrySetResult(message.InvocationResult);
                break;
            case HostMessage.BodyOneofCase.DeployResult:
                Deploy(message.DeployResult.RequestId).TrySetResult(message.DeployResult);
                break;
            case HostMessage.BodyOneofCase.ApiCall when Api(message.ApiCall) is { } answer:
                Pool.Resolve(answer);
                break;
            default:
                break;
        }
    }

    public static Dictionary<string, string> Files(string main, params (string Name, string Code)[] more)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal) { ["main.js"] = main };
        foreach (var (name, code) in more)
        {
            files[name] = code;
        }

        return files;
    }

    public Task<DeployResult> DeployAsync(string scriptId, long version, string main, ScriptLimits? limits = null) =>
        DeployAsync(scriptId, version, Files(main), limits);

    public async Task<DeployResult> DeployAsync(string scriptId, long version, IReadOnlyDictionary<string, string> files, ScriptLimits? limits = null, string entry = "main.js")
    {
        var id = "d" + Interlocked.Increment(ref _next);
        var deploy = new Deploy { RequestId = id, ScriptId = scriptId, Version = version, Entry = entry, Limits = limits ?? new ScriptLimits() };
        deploy.Modules.AddRange(files.Select(f => new ScriptModule { Specifier = f.Key, Code = f.Value }));
        await Pool.DeployAsync(deploy);
        return await Deploy(id).Task.WaitAsync(Wait);
    }

    /// <summary>Starts an invocation and returns the task of its result.</summary>
    public Task<InvocationResult> Start(string scriptId, string handler, string payload = "null")
    {
        var id = "i" + Interlocked.Increment(ref _next);
        var done = Result(id);
        Pool.Invoke(new Invoke { InvocationId = id, ScriptId = scriptId, HandlerId = handler, Payload = payload });
        return done.Task.WaitAsync(Wait);
    }

    public Task<InvocationResult> InvokeAsync(string scriptId, string handler, string payload = "null") => Start(scriptId, handler, payload);

    /// <summary>Waits until a condition on the captured messages holds.</summary>
    public static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not hold in time.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System);
        }
    }

    public void Dispose() => Pool.Dispose();

    private TaskCompletionSource<InvocationResult> Result(string id) =>
        _invocations.GetOrAdd(id, _ => new TaskCompletionSource<InvocationResult>(TaskCreationOptions.RunContinuationsAsynchronously));

    private TaskCompletionSource<DeployResult> Deploy(string id) =>
        _deploys.GetOrAdd(id, _ => new TaskCompletionSource<DeployResult>(TaskCreationOptions.RunContinuationsAsynchronously));
}
