using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Contracts;

/// <summary>An alarm an automation or a script raises (spec ALM §7.4, AUT §7.4, SCR §7).</summary>
/// <param name="Id">Its id, made by the automation from the step: asked for twice, it is raised once.</param>
/// <param name="Automation">The automation; <see langword="null"/>: a script (<see cref="Script"/>).</param>
/// <param name="Run">The run of the automation.</param>
/// <param name="Text">What the alarm says; for one about the automation itself, the name of the automation.</param>
/// <param name="Priority">The priority, 1 to 1000.</param>
/// <param name="Device">The device it is about; <see langword="null"/> for a system alarm.</param>
/// <param name="Identity">Who the automation acts as: they need the right to see the alarm. <see langword="null"/>: the service says that the automation failed.</param>
/// <param name="Error">Why the automation failed.</param>
/// <param name="CountedIn">
/// An alarm the automation raised a moment ago: when it is still open, this one is counted in it instead of raised, because the automation raises too many.
/// </param>
/// <param name="CountedInDevice">The device of that alarm.</param>
public sealed record AutomationAlarm(
    AlarmId Id, AutomationId? Automation, AutomationRunId? Run, string Text, int Priority, DeviceId? Device = null, UserId? Identity = null, string? Error = null,
    AlarmId? CountedIn = null, DeviceId? CountedInDevice = null)
{
    /// <summary>Gets the script that raises it. Its identity needs the right to raise alarms there as well.</summary>
    public ScriptCause? Script { get; init; }

    /// <summary>Gets the script that led to the run of the automation (spec SCR §8).</summary>
    public ScriptCause? Cause { get; init; }

    /// <summary>Gets the key of the rule the alarm shows: <c>script.</c> and the key of the script. The id stays when the script gets another key.</summary>
    public string? ScriptRule { get; init; }
}

/// <summary>Alarms that no rule of the site raises, but an automation or a script.</summary>
public interface IAutomationAlarms
{
    /// <summary>
    /// Raises an alarm; in a cluster it waits until it is in the log, a single node shows it at once and the record follows. One that exists already, also closed in the last 24 hours, is not raised again. The failures of one
    /// automation are one alarm as long as it is open, and are counted.
    /// </summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The id of the alarm; <c>alarms.forbidden</c>, or a <c>pipeline.operation.*</c> error when it is not known whether it was raised: ask again.</returns>
    Task<Result<AlarmId>> RaiseAsync(AutomationAlarm alarm, CancellationToken ct);
}
