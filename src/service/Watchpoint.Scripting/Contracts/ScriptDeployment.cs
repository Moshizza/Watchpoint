namespace Watchpoint.Scripting.Contracts;

/// <summary>A version running in the script host.</summary>
/// <param name="ScriptId">The script.</param>
/// <param name="Version">The version now active.</param>
/// <param name="Handlers">The handlers its top-level code registered: JSON objects <c>{ id, kind, args }</c> (<c>export</c> for exported functions).</param>
/// <param name="Elapsed">The time the deployment took.</param>
public sealed record ScriptDeployment(Guid ScriptId, long Version, IReadOnlyList<string> Handlers, TimeSpan Elapsed);
