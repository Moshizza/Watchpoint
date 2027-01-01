using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Internal.Triggers;
using Watchpoint.Scripting.Tests.Objects;

namespace Watchpoint.Scripting.Tests.NodeSide;

/// <summary>A node-side <see cref="ScriptHostManager"/> on a fake clock with the real script host in-process.</summary>
internal sealed class NodeHarness : IAsyncDisposable, IScriptApiDispatcher, IScriptObserver
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public NodeHarness(ScriptingOptions? options = null, bool licensed = true, TriggerTable? triggers = null)
    {
        Licensed.IsScriptingLicensed = licensed;
        Time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        Host = new InProcessHost();
        // The host's status runs on real time while the node's clock is fake: liveness is not under test here.
        options = (options ?? new ScriptingOptions()) with { ShutdownGrace = TimeSpan.Zero, LivenessTimeout = TimeSpan.FromDays(30) };
        Manager = new ScriptHostManager(options, Host, "memory", this, Licensed, [this], Time, NullLogger.Instance, triggers: triggers);
        Host.Manager = Manager;
    }

    public FakeTimeProvider Time { get; }

    public InProcessHost Host { get; }

    public ScriptHostManager Manager { get; }

    public FakeLicence Licensed { get; } = new();

    public ConcurrentQueue<ScriptApiCall> Calls { get; } = new();

    public ConcurrentQueue<string> Events { get; } = new();

    /// <summary>Gets or sets the answer of the API (default: <c>null</c> at once).</summary>
    public Func<ScriptApiCall, Task<Result<string>>> Api { get; set; } = _ => Task.FromResult<Result<string>>("null");

    /// <summary>Gets or sets an answer that sees when nobody waits for it any longer; it goes before <see cref="Api"/>.</summary>
    public Func<ScriptApiCall, CancellationToken, Task<Result<string>>>? ApiUntil { get; set; }

    public static ScriptDocument Script(Guid id, long version, string main, ScriptLimits? limits = null, TimeSpan? skipStaleAfter = null) =>
        new(id, "script-" + id.ToString("N")[..6], version, "main.js", [new ScriptModuleSource("main.js", main)])
        {
            Limits = limits ?? ScriptLimits.Default,
            SkipStaleAfter = skipStaleAfter,
        };

    /// <summary>The id of a handler that the code registered.</summary>
    public static string HandlerOf(ScriptDeployment deployment, int index = 0) =>
        System.Text.Json.JsonDocument.Parse(deployment.Handlers[index]).RootElement.GetProperty("id").GetString()!;

    public async Task<ScriptDeployment> DeployAsync(ScriptDocument script)
    {
        var result = await Manager.DeployAsync(script, CancellationToken.None).WaitAsync(Wait);
        return result.IsSuccess ? result.Value : throw new InvalidOperationException(result.Error.Code.Value + " " + result.Error.DeveloperDetail);
    }

    public Task<ScriptInvocationResult> InvokeAsync(Guid scriptId, string handler, string payload = "null", DateTimeOffset? occurredAt = null) =>
        Manager.InvokeAsync(new ScriptInvocation(scriptId, handler, payload, occurredAt ?? Time.GetUtcNow()), CancellationToken.None).WaitAsync(Wait);

    public Task<Result<string>> DispatchAsync(ScriptApiCall apiCall, CancellationToken ct)
    {
        Calls.Enqueue(apiCall);
        return ApiUntil?.Invoke(apiCall, ct) ?? Api(apiCall);
    }

    public void OnSuspended(Guid scriptId, string key, int failures) => Events.Enqueue($"suspended {scriptId} {failures}");

    public void OnNotDeployed(Guid scriptId, string key, long version, string code) => Events.Enqueue($"not deployed {scriptId} {version} {code}");

    public void OnResumed(Guid scriptId) => Events.Enqueue($"resumed {scriptId}");

    public void OnLog(Guid scriptId, string invocationId, int level, string message) => Events.Enqueue($"log {message}");

    /// <summary>Waits for a condition (the host runs on real threads).</summary>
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

    public async ValueTask DisposeAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Manager.StopAsync(stop.Token);
    }
}
