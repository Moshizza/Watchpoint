using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Scripting.Contracts;

/// <summary>
/// The node's script host (SCR §4–§6): deploys published scripts into V8 isolates of the script host process, invokes their
/// handlers, applies the failure policy and recovers from host crashes.
/// </summary>
public interface IScriptHost
{
    /// <summary>Gets the state of the script host process.</summary>
    HostState State { get; }

    /// <summary>
    /// Deploys a version (SCR §6): a fresh isolate runs its top-level code (≤ 5 s), then new invocations switch to it and the
    /// previous version drains. Starts the host process when it is not running. A version that fails to load leaves the previous
    /// one running.
    /// </summary>
    /// <param name="script">The compiled version.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The deployment, or <c>scr.licence.missing</c>, <c>scr.script.error</c>, <c>scr.limit.cpu</c>, <c>scr.module.not_allowed</c>, <c>scr.api.invalid_arguments</c>, <c>scr.host.unavailable</c>.</returns>
    Task<Result<ScriptDeployment>> DeployAsync(ScriptDocument script, CancellationToken ct);

    /// <summary>Removes a script: running invocations may finish (drain), events are no longer accepted.</summary>
    /// <param name="scriptId">The script.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task completing when the host acknowledged (or at once when it is not running).</returns>
    Task UndeployAsync(Guid scriptId, CancellationToken ct);

    /// <summary>
    /// Invokes a handler. While the host is down (or restarting), invocations are buffered (≤ 10,000 per script, oldest dropped)
    /// and delivered once the script is deployed again, unless older than <see cref="ScriptDocument.SkipStaleAfter"/>.
    /// </summary>
    /// <param name="invocation">The invocation.</param>
    /// <param name="ct">Stops waiting (the invocation itself still runs).</param>
    /// <returns>How it ended.</returns>
    Task<ScriptInvocationResult> InvokeAsync(ScriptInvocation invocation, CancellationToken ct);

    /// <summary>Resumes a suspended script (SCR §5 failure policy).</summary>
    /// <param name="scriptId">The script.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success, or <c>common.not_found</c> when the script is not published.</returns>
    Task<Result> ResumeAsync(Guid scriptId, CancellationToken ct);

    /// <summary>Gets the runtime state of a published script, or <see langword="null"/>.</summary>
    /// <param name="scriptId">The script.</param>
    /// <returns>Its state.</returns>
    ScriptRuntimeState? GetState(Guid scriptId);
}
