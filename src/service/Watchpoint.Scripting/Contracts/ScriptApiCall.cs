using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Scripting.Contracts;

/// <summary>An API call of a script.</summary>
/// <param name="ScriptId">The script (storage and identity are per script, whatever its version).</param>
/// <param name="ScriptKey">Its key.</param>
/// <param name="Version">The version that made the call.</param>
/// <param name="Identity">The script user the call acts as: that of the version that made it.</param>
/// <param name="InvocationId">The invocation it belongs to (empty for top-level code and timers).</param>
/// <param name="Method">The method (<c>devices.get</c>, <c>storage.set</c>…).</param>
/// <param name="Arguments">The arguments, as a JSON array.</param>
public sealed record ScriptApiCall(Guid ScriptId, string ScriptKey, long Version, UserId Identity, string InvocationId, string Method, string Arguments)
{
    /// <summary>Gets the run it belongs to; <see langword="null"/> for top-level code and timers.</summary>
    public ScriptRun? Run { get; init; }

    /// <summary>Gets how many runs of scripts led to it when it belongs to no run.</summary>
    public int Depth { get; init; } = 1;

    /// <summary>Gets how many calls of the script may be pending at once.</summary>
    public int MaxPending { get; init; } = ScriptLimits.Default.MaxPendingCalls;

    /// <summary>Gets the HTTP entries that the version may use (SCR §9).</summary>
    public IReadOnlyList<Guid> HttpEndpoints { get; init; } = [];

    /// <summary>Gets the events that the version declares (SCR §7 <c>events</c>).</summary>
    public IReadOnlyList<SystemEventDefinition> EventTypes { get; init; } = [];
}
