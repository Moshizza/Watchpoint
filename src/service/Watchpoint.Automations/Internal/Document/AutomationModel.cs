using System.Text.Json;
using Watchpoint.Automations.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Document;

/// <summary>An automation as its document says it (spec AUT §4).</summary>
/// <param name="Id">The automation.</param>
/// <param name="Key">Its key.</param>
/// <param name="Name">Its name.</param>
/// <param name="Enabled">Whether it runs.</param>
/// <param name="Safety">Whether it protects life: it goes on during maintenance and its commands go first.</param>
/// <param name="Identity">The Script user whose rights its steps use.</param>
/// <param name="Location">Where it belongs, for the rights on it; <see langword="null"/> for the whole site.</param>
/// <param name="Trigger">What starts it.</param>
/// <param name="Concurrency">What happens when it is started while it runs.</param>
/// <param name="Variables">Its variables.</param>
/// <param name="Steps">Its steps, those inside of others included.</param>
/// <param name="Flow">The flow it starts with.</param>
/// <param name="FailurePolicy">What happens when a step fails.</param>
/// <param name="Limits">Its limits.</param>
internal sealed record Automation(AutomationId Id, string Key, LocalizedName Name, bool Enabled, bool Safety, UserId Identity, LocationId? Location, Trigger Trigger,
    ConcurrencyRule Concurrency, IReadOnlyList<Variable> Variables, IReadOnlyList<Step> Steps, Flow Flow, FailurePolicy FailurePolicy, Limits Limits);

/// <summary>What happens after a failed step.</summary>
internal enum FailurePolicy
{
    /// <summary>The run ends as failed.</summary>
    Stop,

    /// <summary>The run goes on with the next step.</summary>
    Continue,

    /// <summary>The run ends as failed and an alarm is raised.</summary>
    StopAndAlarm,
}

/// <summary>What happens when an automation starts while it runs (spec AUT §7.2).</summary>
internal enum ConcurrencyPolicy
{
    /// <summary>Both run.</summary>
    Parallel,

    /// <summary>The new run waits.</summary>
    Queue,

    /// <summary>The new run is recorded as skipped.</summary>
    SkipIfRunning,

    /// <summary>The running one is cancelled.</summary>
    Replace,
}

/// <summary>The concurrency of an automation.</summary>
/// <param name="Policy">The policy.</param>
/// <param name="Key">The value runs are told apart by; <see langword="null"/>: all runs count together.</param>
/// <param name="MaxParallel">The most runs at once with <see cref="ConcurrencyPolicy.Parallel"/>.</param>
internal sealed record ConcurrencyRule(ConcurrencyPolicy Policy, TextTemplate? Key, int MaxParallel);

/// <summary>The limits of an automation (spec AUT §4).</summary>
/// <param name="MaxDuration">The longest run.</param>
/// <param name="MaxSteps">The most steps of a run.</param>
/// <param name="MaxStartAge">The oldest start that still runs: an older one is recorded as skipped.</param>
/// <param name="MaxStartsPerMinute">The most starts in a minute.</param>
internal sealed record Limits(TimeSpan MaxDuration, int MaxSteps, TimeSpan MaxStartAge, int MaxStartsPerMinute);

/// <summary>A variable of a flow.</summary>
/// <param name="Name">The name.</param>
/// <param name="Type">The type.</param>
/// <param name="Initial">The value at the start of a run.</param>
internal sealed record Variable(string Name, ExprType Type, WpValue Initial);

/// <summary>Steps that follow each other: those of the automation, or those a step holds itself.</summary>
/// <param name="Key">Its name in a run: empty for the automation, else the step that holds it, with <c>/branch</c> when it holds several.</param>
/// <param name="Path">Where it stands in the document.</param>
/// <param name="Steps">Its own steps, without those they hold.</param>
/// <param name="Edges">What follows what.</param>
internal sealed record Flow(string Key, string Path, IReadOnlyList<Step> Steps, IReadOnlyList<Edge> Edges);

/// <summary>Leads from a step to the next one.</summary>
/// <param name="From">The step.</param>
/// <param name="To">The next step.</param>
/// <param name="Branch">The outcome of the step, for one that decides.</param>
/// <param name="Path">Where the edge stands in the document.</param>
internal sealed record Edge(string From, string To, string? Branch, string Path);

/// <summary>What starts an automation (spec AUT §4.1).</summary>
internal abstract record Trigger
{
    private Trigger()
    {
    }

    /// <summary>A device reports an event.</summary>
    /// <param name="Kinds">The events.</param>
    /// <param name="Scope">The devices.</param>
    /// <param name="Condition">What must hold as well.</param>
    internal sealed record Event(IReadOnlyList<EventPath> Kinds, DeviceSelector Scope, string? Condition) : Trigger;

    /// <summary>A condition on the state of a device becomes true.</summary>
    /// <param name="Scope">The devices.</param>
    /// <param name="Condition">The condition.</param>
    internal sealed record Property(DeviceSelector Scope, string Condition) : Trigger;

    /// <summary>An alarm changes.</summary>
    /// <param name="Transitions">The changes.</param>
    /// <param name="Rules">Only alarms of these rules; empty: of any.</param>
    /// <param name="Scope">Only alarms of these devices.</param>
    /// <param name="MinPriority">The lowest priority.</param>
    /// <param name="MaxPriority">The highest priority.</param>
    /// <param name="Condition">What must hold as well.</param>
    internal sealed record Alarm(IReadOnlyList<AlarmChange> Transitions, IReadOnlyList<AlarmRuleId> Rules, DeviceSelector? Scope, int MinPriority, int MaxPriority,
        string? Condition) : Trigger;

    /// <summary>A command ends.</summary>
    /// <param name="Commands">The commands.</param>
    /// <param name="Outcomes">How they end.</param>
    /// <param name="Scope">Only commands to these devices.</param>
    /// <param name="Condition">What must hold as well.</param>
    internal sealed record CommandResult(IReadOnlyList<CommandPath> Commands, IReadOnlyList<CommandState> Outcomes, DeviceSelector? Scope, string? Condition) : Trigger;

    /// <summary>Somebody starts it.</summary>
    /// <param name="Parameters">What they give.</param>
    internal sealed record Manual(IReadOnlyList<Parameter> Parameters) : Trigger
    {
        /// <inheritdoc />
        public override IReadOnlyList<Parameter> Given => Parameters;
    }

    /// <summary>Another automation starts it.</summary>
    /// <param name="Parameters">What it gives.</param>
    internal sealed record Called(IReadOnlyList<Parameter> Parameters) : Trigger
    {
        /// <inheritdoc />
        public override IReadOnlyList<Parameter> Given => Parameters;
    }

    /// <summary>Another system starts it with a signed request.</summary>
    /// <param name="Parameters">What it sends.</param>
    internal sealed record Webhook(IReadOnlyList<Parameter> Parameters) : Trigger
    {
        /// <inheritdoc />
        public override IReadOnlyList<Parameter> Given => Parameters;
    }

    /// <summary>A time comes.</summary>
    /// <param name="When">The times.</param>
    internal sealed record Schedule(AutomationTimes When) : Trigger;

    /// <summary>Maintenance starts or ends.</summary>
    /// <param name="Changes">Which of the two.</param>
    internal sealed record Maintenance(IReadOnlyList<MaintenanceEdge> Changes) : Trigger;

    /// <summary>A script emits an event.</summary>
    /// <param name="Kinds">The events, <c>script.&lt;key&gt;.&lt;name&gt;</c>.</param>
    /// <param name="Condition">What must hold as well.</param>
    internal sealed record ScriptEvent(IReadOnlyList<string> Kinds, string? Condition) : Trigger;

    /// <summary>Gets a value indicating whether a device is behind the start.</summary>
    public bool HasDevice => this is not (Manual or Called or Webhook or Schedule or Maintenance or ScriptEvent);

    /// <summary>Gets what whoever starts it gives.</summary>
    public virtual IReadOnlyList<Parameter> Given => [];
}

/// <summary>A value given when an automation is started by hand, by another one or by another system.</summary>
/// <param name="Name">The name.</param>
/// <param name="Type">The type.</param>
/// <param name="Required">Whether it must be given.</param>
internal sealed record Parameter(string Name, ExprType Type, bool Required);

/// <summary>What a step that starts another automation waits for.</summary>
internal enum CallAwait
{
    /// <summary>That it runs, or waits for its turn.</summary>
    Started,

    /// <summary>Its end.</summary>
    Finished,
}

/// <summary>What times an automation starts at.</summary>
internal enum ScheduleKind
{
    /// <summary>Those of a cron expression.</summary>
    Cron,

    /// <summary>The start or end of the periods of a calendar.</summary>
    Calendar,

    /// <summary>Sunrise or sunset.</summary>
    Sun,
}

/// <summary>The changes of an alarm an automation can start with.</summary>
internal enum AlarmChange
{
    /// <summary>It is raised.</summary>
    Raised,

    /// <summary>Somebody acknowledges it.</summary>
    Acknowledged,

    /// <summary>Its condition ends.</summary>
    Resolved,

    /// <summary>It is closed.</summary>
    Closed,

    /// <summary>It is escalated.</summary>
    Escalated,
}

/// <summary>Devices by what they are, where they are and how they are marked. An entry may be a placeholder in the target of a step, never in a trigger.</summary>
/// <param name="Devices">The devices.</param>
/// <param name="Locations">The locations, with what is below them.</param>
/// <param name="Types">The types, with those derived from them.</param>
/// <param name="Categories">The categories.</param>
/// <param name="Servers">The servers.</param>
/// <param name="TagsAll">The tags a device must have.</param>
/// <param name="TagsAny">The tags a device must have one of.</param>
internal sealed record DeviceSelector(IReadOnlyList<TextTemplate>? Devices, IReadOnlyList<TextTemplate>? Locations, IReadOnlyList<TypeId>? Types, IReadOnlyList<Category>? Categories,
    IReadOnlyList<TextTemplate>? Servers, IReadOnlyList<TextTemplate>? TagsAll, IReadOnlyList<TextTemplate>? TagsAny)
{
    /// <summary>Gets the lists that may hold placeholders.</summary>
    private IEnumerable<IReadOnlyList<TextTemplate>?> Lists => [Devices, Locations, Servers, TagsAll, TagsAny];

    /// <summary>Gets a value indicating whether nothing is named.</summary>
    public bool IsEmpty => Types is null && Categories is null && Lists.All(l => l is null);

    /// <summary>Gets a value indicating whether an entry is only known in a run.</summary>
    public bool HasPlaceholders => Lists.Any(l => l?.Any(t => !t.IsPlain) == true);

    /// <summary>
    /// The devices this can select: a list with a placeholder is left out, so that the query finds at least every device a run can find.
    /// Without placeholders these are the devices it selects.
    /// </summary>
    /// <returns>The query.</returns>
    public DeviceQuery Widest() => new(
        Servers: Known(Servers, ServerId.From), LocationsSubtree: Known(Locations, LocationId.From), Types: Types, Categories: Categories,
        TagsAll: TagsAll?.Where(t => t.IsPlain).Select(t => TagId.From(Guid.Parse(t.Source))).ToList(), TagsAny: Known(TagsAny, TagId.From), Enabled: true)
    {
        Ids = Known(Devices, DeviceId.From),
    };

    private static List<T>? Known<T>(IReadOnlyList<TextTemplate>? list, Func<Guid, T> id) =>
        list is null || list.Any(t => !t.IsPlain) ? null : [.. list.Select(t => id(Guid.Parse(t.Source)))];
}

/// <summary>A step of a flow (spec AUT §4.1).</summary>
/// <param name="Id">Its id in the flow.</param>
/// <param name="Path">Where it stands in the document.</param>
internal abstract record Step(string Id, string Path)
{
    /// <summary>Gets the outcomes the flow can go on with; empty: it goes on in one way.</summary>
    public virtual IReadOnlyList<string> Branches => [];

    /// <summary>Gets the flows it holds.</summary>
    public virtual IReadOnlyList<Flow> Flows => [];

    /// <summary>Gets a value indicating whether the run ends here.</summary>
    public virtual bool Ends => false;

    /// <summary>Gets whether the flow goes on when it fails; <see langword="null"/>: as the automation says.</summary>
    public virtual bool? GoesOn => null;

    /// <summary>Sends a command to devices.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Target">The devices.</param>
    /// <param name="CommandPath">The command.</param>
    /// <param name="Arguments">The arguments; texts may hold placeholders.</param>
    /// <param name="Await">What the step waits for.</param>
    /// <param name="Timeout">The longest wait.</param>
    /// <param name="Priority">The priority; <see langword="null"/>: that of the command.</param>
    /// <param name="Reason">The reason for the log; <see langword="null"/>: the name of the automation.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails; <see langword="null"/>: as the automation says.</param>
    /// <param name="Outputs">The variables its counts go to, by <c>succeeded</c>, <c>failed</c>, <c>total</c>.</param>
    internal sealed record Command(string Id, string Path, CommandTarget Target, CommandPath CommandPath, JsonElement Arguments, CommandAwait Await, TimeSpan Timeout,
        CommandPriority? Priority, string? Reason, bool? ContinueOnFailure, IReadOnlyDictionary<string, string> Outputs) : Step(Id, Path)
    {
        /// <summary>What a command step counts.</summary>
        public static readonly IReadOnlyList<string> Counts = ["succeeded", "failed", "total"];

        /// <inheritdoc />
        public override bool? GoesOn => ContinueOnFailure;
    }

    /// <summary>Does something outside of the run that is no command.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails; <see langword="null"/>: as the automation says.</param>
    internal abstract record Effect(string Id, string Path, bool? ContinueOnFailure) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override bool? GoesOn => ContinueOnFailure;

        /// <summary>Gets the texts with placeholders, by the field.</summary>
        public abstract IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts { get; }
    }

    /// <summary>Raises an alarm.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Text">What it says.</param>
    /// <param name="Priority">The priority.</param>
    /// <param name="Device">The device it is about, or a placeholder; <see langword="null"/>: a system alarm.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record RaiseAlarm(string Id, string Path, TextTemplate Text, int Priority, TextTemplate? Device, bool? ContinueOnFailure) : Effect(Id, Path, ContinueOnFailure)
    {
        /// <inheritdoc />
        public override IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts => [("text", Text, false), ("deviceId", Device, true)];
    }

    /// <summary>Starts another automation.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Automation">The automation.</param>
    /// <param name="Parameters">What it is given; texts may hold placeholders.</param>
    /// <param name="Waits">Whether the step waits for its end.</param>
    /// <param name="Timeout">How long.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record StartAutomation(string Id, string Path, AutomationId Automation, JsonElement Parameters, bool Waits, TimeSpan Timeout, bool? ContinueOnFailure)
        : Effect(Id, Path, ContinueOnFailure)
    {
        /// <inheritdoc />
        public override IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts => [];
    }

    /// <summary>Changes an alarm: its priority, a comment, or its end.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Alarm">The alarm, or a placeholder.</param>
    /// <param name="Priority">The new priority.</param>
    /// <param name="Comment">The comment.</param>
    /// <param name="Closes">Whether it is closed.</param>
    /// <param name="Report">The report it is closed with.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record ChangeAlarm(string Id, string Path, TextTemplate Alarm, int? Priority, TextTemplate? Comment, bool Closes, TextTemplate? Report, bool? ContinueOnFailure)
        : Effect(Id, Path, ContinueOnFailure)
    {
        /// <summary>Gets the field the comment stands in.</summary>
        public string CommentField { get; init; } = "comment";

        /// <inheritdoc />
        public override IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts => [("alarm", Alarm, true), (CommentField, Comment, false), ("report", Report, false)];
    }

    /// <summary>Sends a message.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="To">Who gets it.</param>
    /// <param name="Channels">How it goes out; <see langword="null"/>: as each recipient prefers.</param>
    /// <param name="Subject">The subject.</param>
    /// <param name="Text">The text.</param>
    /// <param name="Priority">How urgent it is.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record Notify(string Id, string Path, MessageRecipients To, IReadOnlyList<MessageChannel>? Channels, TextTemplate Subject, TextTemplate Text, MessagePriority Priority,
        bool? ContinueOnFailure) : Effect(Id, Path, ContinueOnFailure)
    {
        /// <inheritdoc />
        public override IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts => [("subject", Subject, false), ("text", Text, false)];
    }

    /// <summary>Does something with cameras (spec AUT §7.9).</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Cameras">The cameras.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal abstract record OnCameras(string Id, string Path, CameraChoice Cameras, bool? ContinueOnFailure) : Effect(Id, Path, ContinueOnFailure)
    {
        /// <summary>The most cameras of a step.</summary>
        public const int MaxCameras = 4;

        /// <summary>Gets the text of <c>camerasOf</c>.</summary>
        protected (string Field, TextTemplate? Text, bool IsId) Linked => ("camerasOf", (Cameras as CameraChoice.LinkedTo)?.Device, true);
    }

    /// <summary>Takes a picture of each camera.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Cameras">The cameras.</param>
    /// <param name="Alarm">The alarm the pictures belong to: one the run knows; <see langword="null"/>: none.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record Snapshot(string Id, string Path, CameraChoice Cameras, TextTemplate? Alarm, bool? ContinueOnFailure) : OnCameras(Id, Path, Cameras, ContinueOnFailure)
    {
        /// <inheritdoc />
        public override IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts => [Linked, ("alarm", Alarm, true)];
    }

    /// <summary>Sets a bookmark in the recording of each camera.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Cameras">The cameras.</param>
    /// <param name="Text">What it says.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record Bookmark(string Id, string Path, CameraChoice Cameras, TextTemplate Text, bool? ContinueOnFailure) : OnCameras(Id, Path, Cameras, ContinueOnFailure)
    {
        /// <inheritdoc />
        public override IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts => [Linked, ("text", Text, false)];
    }

    /// <summary>Shows cameras to people beside their work.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Cameras">The cameras.</param>
    /// <param name="Text">What stands with them.</param>
    /// <param name="To">Who sees them.</param>
    /// <param name="Duration">For how long, when nobody closes them.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record ShowOnScreens(string Id, string Path, CameraChoice Cameras, TextTemplate? Text, QuestionAudience To, TimeSpan Duration, bool? ContinueOnFailure)
        : OnCameras(Id, Path, Cameras, ContinueOnFailure)
    {
        /// <inheritdoc />
        public override IReadOnlyList<(string Field, TextTemplate? Text, bool IsId)> Texts => [Linked, ("text", Text, false)];
    }

    /// <summary>Asks people something and waits for the first answer (spec AUT §7.4).</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Audience">Who may answer.</param>
    /// <param name="Kind">What kind of answer it wants.</param>
    /// <param name="Text">The question.</param>
    /// <param name="Translations">The question in other languages.</param>
    /// <param name="Options">What to choose from.</param>
    /// <param name="Timeout">The longest wait.</param>
    /// <param name="Default">The answer when nobody gives one; <see langword="null"/>: the step fails then.</param>
    /// <param name="ContinueOnFailure">Whether the flow goes on when it fails.</param>
    internal sealed record AskOperator(string Id, string Path, QuestionAudience Audience, QuestionKind Kind, TextTemplate Text, IReadOnlyDictionary<string, TextTemplate> Translations,
        IReadOnlyList<QuestionOption> Options, TimeSpan Timeout, string? Default, bool? ContinueOnFailure) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override bool? GoesOn => ContinueOnFailure;
    }

    /// <summary>Goes on with <c>then</c> or <c>else</c>.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Expression">The condition.</param>
    internal sealed record If(string Id, string Path, string Expression) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override IReadOnlyList<string> Branches => ["then", "else"];
    }

    /// <summary>Goes on with the branch of a value, or with <c>default</c>.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Expression">The value.</param>
    /// <param name="Cases">The branches by value.</param>
    internal sealed record Switch(string Id, string Path, string Expression, IReadOnlyList<SwitchCase> Cases) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override IReadOnlyList<string> Branches => [.. Cases.Select(c => c.Branch), "default"];
    }

    /// <summary>Gives a variable a value.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Name">The variable.</param>
    /// <param name="Expression">The value.</param>
    internal sealed record SetVariable(string Id, string Path, string Name, string Expression) : Step(Id, Path);

    /// <summary>Waits for a time.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Duration">How long.</param>
    internal sealed record Wait(string Id, string Path, TimeSpan Duration) : Step(Id, Path);

    /// <summary>Waits until a condition holds (<c>met</c>) or its time is over (<c>timeout</c>).</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Expression">The condition.</param>
    /// <param name="Timeout">The longest wait.</param>
    internal sealed record WaitUntil(string Id, string Path, string Expression, TimeSpan Timeout) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override IReadOnlyList<string> Branches => ["met", "timeout"];
    }

    /// <summary>Goes through a flow several times.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Count">How often.</param>
    /// <param name="Body">The flow.</param>
    internal sealed record Repeat(string Id, string Path, int Count, Flow Body) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override IReadOnlyList<Flow> Flows => [Body];
    }

    /// <summary>Goes through several flows at the same time.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Any">Whether the first one that comes to its end is enough; else all must.</param>
    /// <param name="Ways">The flows.</param>
    internal sealed record Parallel(string Id, string Path, bool Any, IReadOnlyList<Flow> Ways) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override IReadOnlyList<Flow> Flows => Ways;
    }

    /// <summary>Goes through a flow; a failure in it that would end the run leads to <c>failed</c> instead, its end to <c>done</c>.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Body">The flow.</param>
    internal sealed record Try(string Id, string Path, Flow Body) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override IReadOnlyList<string> Branches => ["done", "failed"];

        /// <inheritdoc />
        public override IReadOnlyList<Flow> Flows => [Body];
    }

    /// <summary>Ends the run.</summary>
    /// <param name="Id">The step.</param>
    /// <param name="Path">Its place.</param>
    /// <param name="Failed">Whether the run counts as failed.</param>
    /// <param name="Message">What the run says.</param>
    internal sealed record End(string Id, string Path, bool Failed, TextTemplate? Message) : Step(Id, Path)
    {
        /// <inheritdoc />
        public override bool Ends => true;
    }
}

/// <summary>What kind of answer a question wants.</summary>
internal enum QuestionKind
{
    /// <summary><c>yes</c> or <c>no</c>.</summary>
    Confirm,

    /// <summary>One of its options.</summary>
    Choose,

    /// <summary>A text.</summary>
    Text,
}

/// <summary>Which cameras a step means.</summary>
internal abstract record CameraChoice
{
    private CameraChoice()
    {
    }

    /// <summary>These ones.</summary>
    /// <param name="Ids">The cameras.</param>
    internal sealed record Named(IReadOnlyList<DeviceId> Ids) : CameraChoice;

    /// <summary>Those linked to a device (REG §4, <c>cameraViews</c>).</summary>
    /// <param name="Device">The device, or a placeholder.</param>
    internal sealed record LinkedTo(TextTemplate Device) : CameraChoice;
}

/// <summary>Who may answer a question, or sees what a step shows: whoever is in one of the lists.</summary>
/// <param name="Users">Users.</param>
/// <param name="Groups">Members of user groups.</param>
/// <param name="Workstations">Whoever sits at one of these workstations.</param>
internal sealed record QuestionAudience(IReadOnlyList<Guid> Users, IReadOnlyList<Guid> Groups, IReadOnlyList<Guid> Workstations);

/// <summary>An answer to choose.</summary>
/// <param name="Key">What the flow gets.</param>
/// <param name="Label">What people see.</param>
internal sealed record QuestionOption(string Key, LocalizedName Label);

/// <summary>A branch of a switch.</summary>
/// <param name="Branch">Its name.</param>
/// <param name="Value">The value.</param>
internal sealed record SwitchCase(string Branch, WpValue Value);

/// <summary>What a command step waits for.</summary>
internal enum CommandAwait
{
    /// <summary>The command is accepted.</summary>
    Accepted,

    /// <summary>The device has carried it out, or it failed.</summary>
    Completed,

    /// <summary>The state of the device shows it.</summary>
    Verified,
}

/// <summary>The devices of a command step.</summary>
internal abstract record CommandTarget
{
    private CommandTarget()
    {
    }

    /// <summary>One device.</summary>
    /// <param name="Id">The device, or a placeholder.</param>
    internal sealed record Device(TextTemplate Id) : CommandTarget;

    /// <summary>Several devices.</summary>
    /// <param name="Selector">The devices.</param>
    internal sealed record Several(DeviceSelector Selector) : CommandTarget;
}
