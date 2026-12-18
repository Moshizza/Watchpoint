using Watchpoint.Kernel.Results;

namespace Watchpoint.Scripting.Contracts;

/// <summary>How an invocation ended.</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="Result">The handler's return value as JSON (success only).</param>
/// <param name="Error">The error (failure, limit, suspended, unavailable…), or <see langword="null"/>.</param>
/// <param name="Version">The version that ran it, or 0.</param>
/// <param name="CpuTime">The CPU time it used.</param>
/// <param name="Duration">The time from its start in the host to its end.</param>
public sealed record ScriptInvocationResult(ScriptInvocationOutcome Outcome, string Result, Error? Error, long Version, TimeSpan CpuTime, TimeSpan Duration)
{
    /// <summary>Gets whether the handler succeeded.</summary>
    public bool IsSuccess => Outcome == ScriptInvocationOutcome.Succeeded;
}
