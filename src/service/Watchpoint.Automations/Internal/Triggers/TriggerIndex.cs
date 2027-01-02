using Watchpoint.Automations.Internal.Document;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>Finds the automations a record can start, without looking at the others.</summary>
internal sealed class TriggerIndex
{
    private static readonly IReadOnlyList<LiveAutomation> _none = [];

    private readonly Dictionary<EventPath, List<LiveAutomation>> _events = [];
    private readonly Dictionary<string, List<LiveAutomation>> _scriptEvents = new(StringComparer.Ordinal);
    private readonly Dictionary<PropertyPath, List<LiveAutomation>> _properties = [];
    private readonly Dictionary<AlarmChange, List<LiveAutomation>> _alarms = [];
    private readonly Dictionary<CommandState, List<LiveAutomation>> _commands = [];

    /// <summary>Indexes automations.</summary>
    /// <param name="automations">The published automations; those that are off or cannot run are left out.</param>
    public TriggerIndex(IEnumerable<LiveAutomation> automations)
    {
        ArgumentNullException.ThrowIfNull(automations);
        foreach (var live in automations.Where(a => a.Compiled?.Automation.Enabled == true).OrderBy(a => a.Id.Value))
        {
            switch (live.Compiled!.Automation.Trigger)
            {
                case Trigger.Event t:
                    Add(_events, t.Kinds, live);
                    break;
                case Trigger.ScriptEvent t:
                    Add(_scriptEvents, t.Kinds, live);
                    break;
                case Trigger.Property:
                    Add(_properties, live.Compiled.Expressions[AutomationSubscriber.ConditionPath].ReferencedProperties, live);
                    break;
                case Trigger.Alarm t:
                    Add(_alarms, t.Transitions, live);
                    break;
                case Trigger.CommandResult t:
                    Add(_commands, t.Outcomes, live);
                    break;
            }
        }
    }

    /// <summary>The automations an event can start.</summary>
    /// <param name="kind">The event.</param>
    /// <returns>The automations.</returns>
    public IReadOnlyList<LiveAutomation> Event(EventPath kind) => _events.GetValueOrDefault(kind) ?? _none;

    /// <summary>Gets a value indicating whether events of scripts can start any.</summary>
    public bool HasScriptEvents => _scriptEvents.Count > 0;

    /// <summary>The automations an event of a script can start.</summary>
    /// <param name="kind">The event.</param>
    /// <returns>The automations.</returns>
    public IReadOnlyList<LiveAutomation> ScriptEvent(string kind) => _scriptEvents.GetValueOrDefault(kind) ?? _none;

    /// <summary>The automations whose condition names a property.</summary>
    /// <param name="path">The property.</param>
    /// <returns>The automations.</returns>
    public IReadOnlyList<LiveAutomation> Property(PropertyPath path) => _properties.GetValueOrDefault(path) ?? _none;

    /// <summary>The automations a change of an alarm can start.</summary>
    /// <param name="change">The change.</param>
    /// <returns>The automations.</returns>
    public IReadOnlyList<LiveAutomation> Alarm(AlarmChange change) => _alarms.GetValueOrDefault(change) ?? _none;

    /// <summary>The automations the end of a command can start.</summary>
    /// <param name="outcome">How it ended.</param>
    /// <returns>The automations.</returns>
    public IReadOnlyList<LiveAutomation> Command(CommandState outcome) => _commands.GetValueOrDefault(outcome) ?? _none;

    private static void Add<T>(Dictionary<T, List<LiveAutomation>> index, IEnumerable<T> keys, LiveAutomation live)
        where T : notnull
    {
        foreach (var key in keys.Distinct())
        {
            if (!index.TryGetValue(key, out var list))
            {
                index[key] = list = [];
            }

            list.Add(live);
        }
    }
}
