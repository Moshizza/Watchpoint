using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Contracts;

/// <summary>An alarm an automation raises (spec ALM §7.4, AUT §7.4).</summary>
/// <param name="Id">Its id, made by the automation from the step: asked for twice, it is raised once.</param>
/// <param name="Automation">The automation.</param>
/// <param name="Run">The run.</param>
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
    AlarmId Id, AutomationId Automation, AutomationRunId Run, string Text, int Priority, DeviceId? Device = null, UserId? Identity = null, string? Error = null,
    AlarmId? CountedIn = null, DeviceId? CountedInDevice = null);

/// <summary>Alarms that no rule of the site raises, but an automation.</summary>
public interface IAutomationAlarms
{
    /// <summary>
    /// Raises an alarm. It is shown at once and the record follows; in a cluster the answer waits for the record, because another node may run the partition before. One that exists already, also closed in the last 24 hours, is not raised again. The failures of one
    /// automation are one alarm as long as it is open, and are counted.
    /// </summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The id of the alarm; <c>alarms.forbidden</c>, or a <c>pipeline.operation.*</c> error when it is not known whether it was raised: ask again.</returns>
    Task<Result<AlarmId>> RaiseAsync(AutomationAlarm alarm, CancellationToken ct);
}
