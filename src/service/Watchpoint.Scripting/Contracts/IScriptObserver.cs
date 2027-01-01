namespace Watchpoint.Scripting.Contracts;

/// <summary>Observes scripts (system events, live console, run history — T8.04, T8.06). Handlers must not block.</summary>
public interface IScriptObserver
{
    /// <summary>A published version does not run (system event <c>scripts.notDeployed</c>); the version before it goes on when this node runs one.</summary>
    /// <param name="scriptId">The script.</param>
    /// <param name="key">Its key.</param>
    /// <param name="version">The version.</param>
    /// <param name="code">Why: an error code (SCR §13).</param>
    void OnNotDeployed(Guid scriptId, string key, long version, string code)
    {
    }

    /// <summary>A script was suspended after too many failures (system event <c>scripts.suspended</c>).</summary>
    /// <param name="scriptId">The script.</param>
    /// <param name="key">Its key.</param>
    /// <param name="failures">The failures within the window.</param>
    void OnSuspended(Guid scriptId, string key, int failures)
    {
    }

    /// <summary>A suspended script was resumed (by hand or after the cooldown).</summary>
    /// <param name="scriptId">The script.</param>
    void OnResumed(Guid scriptId)
    {
    }

    /// <summary>A script wrote a log line.</summary>
    /// <param name="scriptId">The script.</param>
    /// <param name="invocationId">The invocation, or empty.</param>
    /// <param name="level">1 debug, 2 info, 3 warn, 4 error.</param>
    /// <param name="message">The line.</param>
    void OnLog(Guid scriptId, string invocationId, int level, string message)
    {
    }
}
