namespace Watchpoint.Scripting.Contracts;

/// <summary>A call of one handler of a script (a trigger's event, an automation's call, a webhook).</summary>
/// <param name="ScriptId">The script.</param>
/// <param name="HandlerId">The handler (<c>event:1</c>, <c>export:countPeople</c>…).</param>
/// <param name="Payload">The argument, as JSON (at most 1 MiB).</param>
/// <param name="OccurredAt">When the event happened (for <see cref="ScriptDocument.SkipStaleAfter"/>).</param>
public sealed record ScriptInvocation(Guid ScriptId, string HandlerId, string Payload, DateTimeOffset OccurredAt);
