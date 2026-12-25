using System.Text.Json;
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
/// <param name="Steps">Its steps.</param>
/// <param name="Edges">What follows what.</param>
/// <param name="FailurePolicy">What happens when a step fails.</param>
/// <param name="Limits">Its limits.</param>
internal sealed record Automation(AutomationId Id, string Key, LocalizedName Name, bool Enabled, bool Safety, UserId Identity, LocationId? Location, Trigger Trigger,
    ConcurrencyRule Concurrency, IReadOnlyList<Variable> Variables, IReadOnlyList<Step> Steps, IReadOnlyList<Edge> Edges, FailurePolicy FailurePolicy, Limits Limits);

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
    internal sealed record Manual(IReadOnlyList<Parameter> Parameters) : Trigger;
}

/// <summary>A value given when an automation is started by hand.</summary>
/// <param name="Name">The name.</param>
/// <param name="Type">The type.</param>
/// <param name="Required">Whether it must be given.</param>
internal sealed record Parameter(string Name, ExprType Type, bool Required);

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

    /// <summary>Gets a value indicating whether the run ends here.</summary>
    public virtual bool Ends => false;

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
