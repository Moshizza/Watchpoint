using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Contracts;

/// <summary>The state of an alarm (spec ALM §7.1).</summary>
public enum AlarmState
{
    /// <summary>Raised, not acknowledged, condition present.</summary>
    Active,

    /// <summary>Acknowledged, condition present.</summary>
    Acknowledged,

    /// <summary>Condition gone, not acknowledged.</summary>
    ActiveResolved,

    /// <summary>Acknowledged and condition gone.</summary>
    Resolved,

    /// <summary>Set aside for a while by an operator.</summary>
    Shelved,

    /// <summary>Finished.</summary>
    Closed,
}

/// <summary>What an alarm is about: a device, or the system itself (system rules).</summary>
/// <param name="Device">The device; <see langword="null"/> for a system alarm.</param>
/// <param name="Automation">The automation that raised the alarm; <see langword="null"/> for one of a rule of the site.</param>
/// <param name="Script">The script that raised it.</param>
public sealed record AlarmSource(DeviceId? Device, AutomationId? Automation = null, ScriptId? Script = null)
{
    /// <summary>Gets the source of system alarms.</summary>
    public static AlarmSource System { get; } = new((DeviceId?)null);
}

/// <summary>Who owns an alarm: a user or a user group.</summary>
/// <param name="User">The user.</param>
/// <param name="Group">The user group.</param>
public sealed record AlarmOwner(UserId? User, UserGroupId? Group);

/// <summary>An operator's answer to a procedure step.</summary>
/// <param name="Value">The answer (text, choice key, or <c>true</c>/<c>false</c>).</param>
/// <param name="FalseAlarm">The operator calls the alarm a false alarm.</param>
public sealed record ProcedureAnswer(string Value, bool FalseAlarm = false);

/// <summary>Who does something to an alarm (spec ALM §7.3).</summary>
/// <param name="User">The person, or the identity an automation acts as (without a session): their rights decide; <see langword="null"/> for the system.</param>
/// <param name="Session">The session.</param>
/// <param name="ClientKind">The client kind.</param>
/// <param name="WorkstationId">The id of the workstation of the session, when it has one.</param>
/// <param name="WorkstationName">The name the client gave its workstation, not verified, when there is no <paramref name="WorkstationId"/>.</param>
public sealed record AlarmActor(UserId? User, SessionId? Session, ClientKind ClientKind, string? WorkstationId = null, string? WorkstationName = null)
{
    /// <summary>Gets the system as actor (auto-close, shelve expiry, escalation).</summary>
    public static AlarmActor System { get; } = new(null, null, ClientKind.Api);

    /// <summary>
    /// Gets the id of the request, when the actor may repeat it: the same request again has the same id and does nothing twice, also when another
    /// node answers it.
    /// </summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public Guid? Request { get; init; }

    /// <summary>Gets the run of an automation that does it: what follows from it is known to come from there (spec AUT §7.2).</summary>
    public AutomationRunId? Run { get; init; }

    /// <summary>Gets the script that does it, with its run (spec SCR §7).</summary>
    public ScriptCause? Script { get; init; }

    /// <summary>Gets the script that led to it, when somebody else does it: an automation that the script set off (spec SCR §8).</summary>
    public ScriptCause? Cause { get; init; }
}

/// <summary>An alarm (spec ALM §7.1).</summary>
public sealed record Alarm
{
    /// <summary>Gets the id.</summary>
    public required AlarmId Id { get; init; }

    /// <summary>Gets the rule.</summary>
    public required AlarmRuleId RuleId { get; init; }

    /// <summary>Gets the rule version when raised.</summary>
    public required long RuleVersion { get; init; }

    /// <summary>Gets the rule key.</summary>
    public required string RuleKey { get; init; }

    /// <summary>Gets the source.</summary>
    public required AlarmSource Source { get; init; }

    /// <summary>Gets the partition.</summary>
    public required int Partition { get; init; }

    /// <summary>Gets the state.</summary>
    public required AlarmState State { get; init; }

    /// <summary>Gets the state a shelved alarm returns to.</summary>
    public AlarmState? StateBeforeShelve { get; init; }

    /// <summary>Gets the priority (1 to 1000, higher is more urgent).</summary>
    public required int Priority { get; init; }

    /// <summary>Gets the priority when raised.</summary>
    public required int InitialPriority { get; init; }

    /// <summary>Gets the title.</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(AlarmMessageConverter))]
    public required Message Title { get; init; }

    /// <summary>Gets when it was raised.</summary>
    public required DateTimeOffset RaisedAt { get; init; }

    /// <summary>Gets the latest occurrence.</summary>
    public required DateTimeOffset LastOccurrenceAt { get; init; }

    /// <summary>Gets the number of occurrences.</summary>
    public int Count { get; init; } = 1;

    /// <summary>Gets a value indicating whether the source is still abnormal.</summary>
    public bool ConditionActive { get; init; } = true;

    /// <summary>Gets when it was acknowledged.</summary>
    public DateTimeOffset? AcknowledgedAt { get; init; }

    /// <summary>Gets who acknowledged it.</summary>
    public UserId? AcknowledgedBy { get; init; }

    /// <summary>Gets when the condition ended.</summary>
    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>Gets when it was closed.</summary>
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>Gets who closed it.</summary>
    public UserId? ClosedBy { get; init; }

    /// <summary>Gets the closing report.</summary>
    public string? Report { get; init; }

    /// <summary>Gets the owner.</summary>
    public AlarmOwner? Owner { get; init; }

    /// <summary>Gets when the shelving ends.</summary>
    public DateTimeOffset? ShelvedUntil { get; init; }

    /// <summary>Gets who shelved it.</summary>
    public UserId? ShelvedBy { get; init; }

    /// <summary>Gets the reason it was shelved.</summary>
    public string? ShelveReason { get; init; }

    /// <summary>Gets the escalation level.</summary>
    public int EscalationLevel { get; init; }

    /// <summary>Gets the procedure.</summary>
    public ProcedureId? Procedure { get; init; }

    /// <summary>Gets the procedure version.</summary>
    public long? ProcedureVersion { get; init; }

    /// <summary>Gets the procedure answers by step id.</summary>
    public IReadOnlyDictionary<string, ProcedureAnswer> ProcedureAnswers { get; init; } = new Dictionary<string, ProcedureAnswer>();

    /// <summary>Gets the envelope id of the record that raised it.</summary>
    public Guid TriggerRecordId { get; init; }

    /// <summary>Gets the cameras linked to the source.</summary>
    public IReadOnlyList<DeviceId> LinkedCameras { get; init; } = [];

    /// <summary>Gets who gets to see it.</summary>
    public AlarmAudience Audience { get; init; } = AlarmAudience.Everyone;

    /// <summary>Gets the lifecycle policy of its rule when raised.</summary>
    public LifecyclePolicy Policy { get; init; } = new();

    /// <summary>Gets the indexes of the rule's escalation steps that fired; each fires once (ALM §11).</summary>
    public IReadOnlyList<int> EscalatedSteps { get; init; } = [];

    /// <summary>Gets a value indicating whether an escalation step asked for a louder sound (live item flag, ALM §11).</summary>
    public bool LouderSound { get; init; }

    /// <summary>Gets a value indicating whether the alarm is open (not closed).</summary>
    public bool IsOpen => State != AlarmState.Closed;
}
