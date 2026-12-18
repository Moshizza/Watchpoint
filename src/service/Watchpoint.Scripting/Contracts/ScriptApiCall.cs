namespace Watchpoint.Scripting.Contracts;

/// <summary>An API call of a script.</summary>
/// <param name="ScriptId">The script (storage and identity are per script, whatever its version).</param>
/// <param name="ScriptKey">Its key.</param>
/// <param name="Version">The version that made the call.</param>
/// <param name="InvocationId">The invocation it belongs to (empty for top-level code and timers).</param>
/// <param name="Method">The method (<c>devices.get</c>, <c>storage.set</c>…).</param>
/// <param name="Arguments">The arguments, as a JSON array.</param>
public sealed record ScriptApiCall(Guid ScriptId, string ScriptKey, long Version, string InvocationId, string Method, string Arguments);
