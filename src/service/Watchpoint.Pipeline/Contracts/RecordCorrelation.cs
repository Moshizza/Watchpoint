using Watchpoint.Kernel.Ids;

namespace Watchpoint.Pipeline.Contracts;

/// <summary>What a record is correlated with (spec PIP §5.2, <c>corr</c>).</summary>
/// <param name="Command">The command that caused the record, if any.</param>
/// <param name="Alarm">The alarm the record belongs to, if any.</param>
/// <param name="AutomationRun">The automation run that caused the record, if any.</param>
/// <param name="Script">The script that caused the record, if one did.</param>
public sealed record RecordCorrelation(CommandId? Command = null, AlarmId? Alarm = null, AutomationRunId? AutomationRun = null, ScriptCause? Script = null)
{
    /// <summary>No correlation.</summary>
    public static RecordCorrelation None { get; } = new();
}

/// <summary>The script that caused a record (spec SCR §7).</summary>
/// <param name="Id">The script.</param>
/// <param name="Run">Its run; <see langword="null"/> for what it does outside of one: when it is loaded, and in timers.</param>
/// <param name="Depth">How many runs of scripts led here, this one included: 1 when something else than a script began it.</param>
public sealed record ScriptCause(ScriptId Id, ScriptRunId? Run, int Depth);
