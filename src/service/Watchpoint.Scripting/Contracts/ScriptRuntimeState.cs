namespace Watchpoint.Scripting.Contracts;

/// <summary>The runtime state of a published script.</summary>
/// <param name="ScriptId">The script.</param>
/// <param name="Version">The published version.</param>
/// <param name="Deployed">Whether that version runs in the host now.</param>
/// <param name="Suspended">Whether it is suspended (failure policy).</param>
/// <param name="RecentFailures">Failures within the failure window.</param>
/// <param name="Buffered">Invocations buffered while it is not deployed.</param>
public sealed record ScriptRuntimeState(Guid ScriptId, long Version, bool Deployed, bool Suspended, int RecentFailures, int Buffered);
