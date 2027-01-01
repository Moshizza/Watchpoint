using Watchpoint.Kernel.Ids;

namespace Watchpoint.Scripting.Contracts;

/// <summary>A call of one handler of a script (a trigger's event, an automation's call, a webhook).</summary>
/// <param name="ScriptId">The script.</param>
/// <param name="HandlerId">The handler (<c>event:1</c>, <c>export:countPeople</c>…).</param>
/// <param name="Payload">The argument, as JSON (at most 1 MiB).</param>
/// <param name="OccurredAt">When the event happened (for <see cref="ScriptDocument.SkipStaleAfter"/>).</param>
public sealed record ScriptInvocation(Guid ScriptId, string HandlerId, string Payload, DateTimeOffset OccurredAt)
{
    /// <summary>Gets how many runs of scripts led to this one, itself included: 1 when something else than a script caused the event.</summary>
    public int Depth { get; init; } = 1;
}

/// <summary>A run of a script: one invocation.</summary>
/// <param name="Id">Its id, made by the node.</param>
/// <param name="Depth">How many runs of scripts led to it, itself included.</param>
public sealed record ScriptRun(ScriptRunId Id, int Depth);
