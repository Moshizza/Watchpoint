using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Documents;

namespace Watchpoint.Alarms.Contracts;

/// <summary>An alarm rule (spec ALM §4.1): what raises an alarm, for which devices, and how the alarm behaves.</summary>
public sealed record AlarmRule
{
    /// <summary>Gets the id.</summary>
    public required AlarmRuleId Id { get; init; }

    /// <summary>Gets the unique key (<c>^[a-z][a-zA-Z0-9.-]{1,99}$</c>); templates use <c>std.…</c>.</summary>
    public required string Key { get; init; }

    /// <summary>Gets the name.</summary>
    public required LocalizedName Name { get; init; }

    /// <summary>Gets a resource key or text describing the rule.</summary>
    public string? DescriptionKeyOrText { get; init; }

    /// <summary>Gets a value indicating whether the rule is enabled.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Gets the key of the type template the rule was created from.</summary>
    public string? TemplateKey { get; init; }

    /// <summary>Gets the scope.</summary>
    public required RuleScope Scope { get; init; }

    /// <summary>Gets the trigger.</summary>
    public required RuleTrigger Trigger { get; init; }

    /// <summary>Gets an extra boolean CEL condition.</summary>
    public string? Condition { get; init; }

    /// <summary>Gets the calendar the rule is active in.</summary>
    public string? ActiveCalendar { get; init; }

    /// <summary>Gets a value indicating whether <see cref="ActiveCalendar"/> is inverted (active outside it).</summary>
    public bool ActiveCalendarInverted { get; init; }

    /// <summary>Gets the priority, 1 (highest) to 1000.</summary>
    public required int Priority { get; init; }

    /// <summary>Gets the priorities by calendar; the first active calendar wins.</summary>
    public IReadOnlyList<CalendarPriority> PriorityByCalendar { get; init; } = [];

    /// <summary>Gets the delay before the alarm is raised (0 to 24 h).</summary>
    public TimeSpan StartDelay { get; init; }

    /// <summary>Gets the delay before the alarm resolves (0 to 24 h).</summary>
    public TimeSpan EndDelay { get; init; }

    /// <summary>Gets the lifecycle policy.</summary>
    public required LifecyclePolicy Lifecycle { get; init; }

    /// <summary>Gets the procedure.</summary>
    public ProcedureId? Procedure { get; init; }

    /// <summary>Gets the actions.</summary>
    public IReadOnlyList<AlarmActionSpec> Actions { get; init; } = [];

    /// <summary>Gets the escalation steps, ordered by <see cref="EscalationStep.After"/>.</summary>
    public IReadOnlyList<EscalationStep> Escalation { get; init; } = [];

    /// <summary>Gets the audience.</summary>
    public AlarmAudience Audience { get; init; } = AlarmAudience.Everyone;

    /// <summary>Gets the display hints.</summary>
    public AlarmDisplay Display { get; init; } = new();

    /// <summary>Gets a value indicating whether the rule still runs for devices in maintenance (default: skipped, ALM-U-104).</summary>
    public bool EvaluateInMaintenance { get; init; }

    /// <summary>Gets the version.</summary>
    public long Version { get; init; }
}

/// <summary>A priority that applies while a calendar is active.</summary>
/// <param name="Calendar">The calendar key.</param>
/// <param name="Priority">The priority.</param>
public sealed record CalendarPriority(string Calendar, int Priority);

/// <summary>
/// The devices a rule applies to (spec ALM §4.1). Non-null lists are ANDed, the items of a list ORed. An empty scope
/// (everything <see langword="null"/>, <see cref="System"/> false) is invalid.
/// </summary>
/// <param name="Devices">Devices.</param>
/// <param name="Types">Device types, with their descendants (IsA).</param>
/// <param name="Categories">Categories.</param>
/// <param name="LocationsSubtree">Locations, with their descendants.</param>
/// <param name="Servers">Servers.</param>
/// <param name="TagsAll">Tags the device must all have.</param>
/// <param name="TagsAny">Tags of which the device has at least one.</param>
/// <param name="TagsExclude">Tags the device must not have.</param>
/// <param name="System">The rule is on system events (no device).</param>
public sealed record RuleScope(
    IReadOnlyList<DeviceId>? Devices = null,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<TypeId>? Types = null,
    IReadOnlyList<Category>? Categories = null,
    IReadOnlyList<LocationId>? LocationsSubtree = null,
    IReadOnlyList<ServerId>? Servers = null,
    IReadOnlyList<TagId>? TagsAll = null,
    IReadOnlyList<TagId>? TagsAny = null,
    IReadOnlyList<TagId>? TagsExclude = null,
    bool System = false)
{
    /// <summary>Gets a value indicating whether the scope depends on where devices are or which they are (devices, locations, servers, tags).</summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public bool NamesPlaces => Devices is not null || LocationsSubtree is not null || Servers is not null || TagsAll is not null || TagsAny is not null;

    /// <summary>Initializes a scope from its stored form (<paramref name="typeKeys"/> as text).</summary>
    /// <param name="devices">Devices.</param>
    /// <param name="typeKeys">Device type ids as text.</param>
    /// <param name="categories">Categories.</param>
    /// <param name="locationsSubtree">Locations.</param>
    /// <param name="servers">Servers.</param>
    /// <param name="tagsAll">Tags all.</param>
    /// <param name="tagsAny">Tags any.</param>
    /// <param name="tagsExclude">Tags excluded.</param>
    /// <param name="system">System scope.</param>
    [System.Text.Json.Serialization.JsonConstructor]
    public RuleScope(IReadOnlyList<DeviceId>? devices, IReadOnlyList<string>? typeKeys, IReadOnlyList<Category>? categories, IReadOnlyList<LocationId>? locationsSubtree,
        IReadOnlyList<ServerId>? servers, IReadOnlyList<TagId>? tagsAll, IReadOnlyList<TagId>? tagsAny, IReadOnlyList<TagId>? tagsExclude, bool system)
        : this(devices, typeKeys?.Select(TypeId.FromTrusted).ToList(), categories, locationsSubtree, servers, tagsAll, tagsAny, tagsExclude, system)
    {
    }

    /// <summary>Gets or sets <see cref="Types"/> as text, the form stored in documents (string ids have no source-generated JSON converter).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("types")]
    public IReadOnlyList<string>? TypeKeys
    {
        get => Types?.Select(t => t.Value).ToList();
        init => Types = value?.Select(TypeId.FromTrusted).ToList();
    }

    /// <summary>Gets a value indicating whether the scope selects nothing (invalid).</summary>
    public bool IsEmpty => !System && Devices is null && Types is null && Categories is null && LocationsSubtree is null && Servers is null
        && TagsAll is null && TagsAny is null && TagsExclude is null;
}

/// <summary>What starts an alarm (spec ALM §4.1). Serialised with a <c>type</c> discriminator.</summary>
[System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(OnEvent), "event")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(OnState), "state")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(OnHealth), "health")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(OnCount), "count")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(OnSequence), "sequence")]
public abstract record RuleTrigger
{
    /// <summary>An event of one of the kinds (<c>doorPosition.forced</c>, <c>sysevent:identity.accountLocked</c>), optionally filtered on its payload.</summary>
    /// <param name="Kinds">The kinds.</param>
    /// <param name="PayloadCondition">A CEL condition with <c>event</c>.</param>
    /// <param name="End">How the alarm ends.</param>
    public sealed record OnEvent(IReadOnlyList<string> Kinds, string? PayloadCondition, EndMode End) : RuleTrigger;

    /// <summary>A condition on the device state; the alarm lasts while it is true.</summary>
    /// <param name="Condition">A CEL boolean with <c>device</c>.</param>
    public sealed record OnState(string Condition) : RuleTrigger;

    /// <summary>A health match; the alarm lasts while it matches.</summary>
    /// <param name="Connectivity">The connectivity values that match.</param>
    /// <param name="AnyFaults">The faults that match (any); empty matches no fault.</param>
    public sealed record OnHealth(IReadOnlyList<Connectivity> Connectivity, IReadOnlyList<string> AnyFaults) : RuleTrigger;

    /// <summary>N events within a window.</summary>
    /// <param name="Kinds">The kinds.</param>
    /// <param name="PayloadCondition">A CEL condition with <c>event</c>.</param>
    /// <param name="Count">2 to 1000.</param>
    /// <param name="Within">The window.</param>
    /// <param name="PerDevice">Counts per device instead of per rule.</param>
    /// <param name="End">How the alarm ends.</param>
    public sealed record OnCount(IReadOnlyList<string> Kinds, string? PayloadCondition, int Count, TimeSpan Within, bool PerDevice, EndMode End) : RuleTrigger;

    /// <summary>Events in order within a window.</summary>
    /// <param name="Steps">2 to 5 steps.</param>
    /// <param name="Within">The window.</param>
    /// <param name="SameDevice">All steps come from the same device.</param>
    /// <param name="End">How the alarm ends.</param>
    public sealed record OnSequence(IReadOnlyList<SequenceStep> Steps, TimeSpan Within, bool SameDevice, EndMode End) : RuleTrigger;
}

/// <summary>A step of a sequence.</summary>
/// <param name="Kinds">The kinds.</param>
/// <param name="PayloadCondition">A CEL condition with <c>event</c>.</param>
/// <param name="Absent">The step is "and no such event" between its neighbours.</param>
public sealed record SequenceStep(IReadOnlyList<string> Kinds, string? PayloadCondition, bool Absent);

/// <summary>How the alarm of an event-type trigger ends. Serialised with a <c>type</c> discriminator.</summary>
[System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Immediate), "immediate")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(OnEvent), "event")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(OnCondition), "condition")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(Manual), "manual")]
public abstract record EndMode
{
    /// <summary>Resolved right after raising (event alarms).</summary>
    public sealed record Immediate : EndMode;

    /// <summary>Resolved by an event of one of the kinds.</summary>
    /// <param name="Kinds">The kinds.</param>
    public sealed record OnEvent(IReadOnlyList<string> Kinds) : EndMode;

    /// <summary>Resolved when the condition on the device is true.</summary>
    /// <param name="Condition">A CEL boolean with <c>device</c>.</param>
    public sealed record OnCondition(string Condition) : EndMode;

    /// <summary>Only an operator closes it.</summary>
    public sealed record Manual : EndMode;
}

/// <summary>The lifecycle policy of a rule's alarms (spec ALM §4.1, §7).</summary>
/// <param name="AcknowledgeRequired">Acknowledgement is needed.</param>
/// <param name="ReportRequired">A report is needed to close.</param>
/// <param name="AutoCloseWhenResolvedAndAcknowledged">Closes by itself when resolved and acknowledged.</param>
/// <param name="AllowCloseWhileActive">An operator may close an alarm whose condition still holds.</param>
/// <param name="Repeat">What a repeat does.</param>
/// <param name="MaxShelve">The longest an alarm can be shelved.</param>
public sealed record LifecyclePolicy(bool AcknowledgeRequired = true, bool ReportRequired = false, bool AutoCloseWhenResolvedAndAcknowledged = true,
    bool AllowCloseWhileActive = false, RepeatBehaviour Repeat = RepeatBehaviour.Counter, TimeSpan? MaxShelve = null);

/// <summary>What a repeated trigger of an open alarm does.</summary>
public enum RepeatBehaviour
{
    /// <summary>Increments the counter of the open alarm.</summary>
    Counter,

    /// <summary>Creates a separate alarm.</summary>
    NewAlarm,
}

/// <summary>An escalation step (spec ALM §11).</summary>
/// <param name="After">When, after the alarm entered the state.</param>
/// <param name="When">The state.</param>
/// <param name="RaisePriorityTo">A new priority.</param>
/// <param name="NotifyGroups">Groups to notify.</param>
/// <param name="LouderSound">Louder sound.</param>
/// <param name="RepeatCountThreshold">The repeat count for <see cref="EscalationWhen.RepeatedCount"/>.</param>
public sealed record EscalationStep(TimeSpan After, EscalationWhen When, int? RaisePriorityTo, IReadOnlyList<UserGroupId> NotifyGroups, bool LouderSound,
    int? RepeatCountThreshold);

/// <summary>The condition of an escalation step.</summary>
public enum EscalationWhen
{
    /// <summary>Still not acknowledged.</summary>
    NotAcknowledged,

    /// <summary>Still not resolved.</summary>
    NotResolved,

    /// <summary>Still not closed.</summary>
    NotClosed,

    /// <summary>Repeated often enough.</summary>
    RepeatedCount,
}

/// <summary>An action of an alarm (spec ALM §14).</summary>
/// <param name="On">When it runs.</param>
/// <param name="Kind">What it does.</param>
/// <param name="Parameters">Its parameters.</param>
public sealed record AlarmActionSpec(AlarmActionOn On, AlarmActionKind Kind, JsonElement Parameters);

/// <summary>When an alarm action runs.</summary>
public enum AlarmActionOn
{
    /// <summary>Raised.</summary>
    Raised,

    /// <summary>Acknowledged.</summary>
    Acknowledged,

    /// <summary>Resolved.</summary>
    Resolved,

    /// <summary>Closed.</summary>
    Closed,

    /// <summary>Escalated.</summary>
    Escalated,
}

/// <summary>The kind of an alarm action.</summary>
public enum AlarmActionKind
{
    /// <summary>A device command.</summary>
    Command,

    /// <summary>An automation.</summary>
    Automation,

    /// <summary>A notification.</summary>
    Notify,

    /// <summary>A camera snapshot.</summary>
    Snapshot,

    /// <summary>A popup.</summary>
    Popup,

    /// <summary>A video bookmark.</summary>
    Bookmark,

    /// <summary>A script.</summary>
    Script,
}

/// <summary>Who sees an alarm.</summary>
/// <param name="UserGroups">The user groups.</param>
/// <param name="Workstations">The workstations.</param>
public sealed record AlarmAudience(IReadOnlyList<UserGroupId> UserGroups, IReadOnlyList<WorkstationId> Workstations)
{
    /// <summary>Gets the audience of everyone.</summary>
    public static AlarmAudience Everyone { get; } = new([], []);
}

/// <summary>Display hints.</summary>
/// <param name="Sound">The sound.</param>
/// <param name="Popup">Whether to pop up.</param>
/// <param name="Color">The colour.</param>
/// <param name="TitleKey">The translation key of the alarm title (spec ALM §7.1, templates); <see langword="null"/> uses <c>alarms.title</c> with the rule name.</param>
/// <param name="TitleArgs">The members of the triggering event payload passed to the title as arguments (besides <c>name</c>, the rule name).</param>
public sealed record AlarmDisplay(string? Sound = null, bool? Popup = null, string? Color = null, string? TitleKey = null, IReadOnlyList<string>? TitleArgs = null);

/// <summary>A change of a rule for a part of the site (spec ALM §4.3).</summary>
/// <param name="Id">The id.</param>
/// <param name="Rule">The rule.</param>
/// <param name="AppliesTo">Devices, locations or tags it applies to.</param>
/// <param name="Enabled">Enables or disables.</param>
/// <param name="Priority">A new priority.</param>
/// <param name="StartDelay">A new start delay.</param>
/// <param name="EndDelay">A new end delay.</param>
/// <param name="Procedure">A new procedure.</param>
/// <param name="Version">The version.</param>
public sealed record RuleOverride(Guid Id, AlarmRuleId Rule, RuleScope AppliesTo, bool? Enabled, int? Priority, TimeSpan? StartDelay, TimeSpan? EndDelay,
    ProcedureId? Procedure, long Version);
