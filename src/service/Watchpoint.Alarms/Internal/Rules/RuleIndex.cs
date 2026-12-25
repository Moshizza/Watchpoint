using System.Text.RegularExpressions;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>
/// The rules of one rule-set version, indexed for evaluation (spec ALM §4.3); built whole and swapped atomically.
/// </summary>
internal sealed partial class RuleIndex
{
    private static readonly IReadOnlyList<CompiledRule> _none = [];

    private readonly Dictionary<string, List<CompiledRule>> _byEvent = new(StringComparer.Ordinal);
    private readonly Dictionary<PropertyPath, List<CompiledRule>> _byProperty = [];
    private readonly List<CompiledRule> _health = [];
    private readonly List<CompiledRule> _overall = [];
    private readonly List<CompiledRule> _registry = [];
    private readonly List<CompiledRule> _time = [];

    private RuleIndex(IReadOnlyList<CompiledRule> rules)
    {
        Rules = rules;
    }

    /// <summary>Gets an empty index.</summary>
    public static RuleIndex Empty { get; } = new([]);

    /// <summary>Gets every rule of the version.</summary>
    public IReadOnlyList<CompiledRule> Rules { get; }

    /// <summary>Gets the rules that matter for health records: health triggers and rules that reference <c>health</c>.</summary>
    public IReadOnlyList<CompiledRule> HealthRules => _health;

    /// <summary>Gets the rules that read <c>device.overall</c>: candidates for a change of any property (and of health, <see cref="HealthRules"/>).</summary>
    public IReadOnlyList<CompiledRule> OverallRules => _overall;

    /// <summary>
    /// Gets the rules that read what the registry knows of the device (<c>device.tags</c>…): candidates for a change of any property (and of health,
    /// <see cref="HealthRules"/>), because no property names them, and looked at again when the registry changed.
    /// </summary>
    public IReadOnlyList<CompiledRule> RegistryRules => _registry;

    /// <summary>Gets the rules re-evaluated on ticks and calendar edges (<c>now</c>, calendars, <c>ActiveCalendar</c>, <c>changedAgo</c>, <c>quality</c>).</summary>
    public IReadOnlyList<CompiledRule> TimeRules => _time;

    /// <summary>Builds an index.</summary>
    /// <param name="rules">The compiled rules.</param>
    /// <returns>The index.</returns>
    public static RuleIndex Build(IEnumerable<CompiledRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var index = new RuleIndex([.. rules]);
        foreach (var rule in index.Rules)
        {
            foreach (var kind in KindsOf(rule.Rule.Trigger))
            {
                Add(index._byEvent, kind, rule);
            }

            foreach (var property in rule.ReferencedProperties)
            {
                Add(index._byProperty, property, rule);
            }

            // The overall state is computed from every property and from health: a rule reading it is a candidate for any change of both.
            var overall = rule.Expressions.Values.Any(e => OverallReference().IsMatch(e.Source));
            if (overall)
            {
                index._overall.Add(rule);
            }

            if (rule.RegistryDependent)
            {
                index._registry.Add(rule);
            }

            if (overall || rule.RegistryDependent || rule.Rule.Trigger is RuleTrigger.OnHealth || rule.Expressions.Values.Any(e => HealthReference().IsMatch(e.Source)))
            {
                index._health.Add(rule);
            }

            if (rule.TimeDependent)
            {
                index._time.Add(rule);
            }
        }

        return index;
    }

    /// <summary>Gets the rules that an event kind can raise, count, advance or end.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The rules.</returns>
    public IReadOnlyList<CompiledRule> ForEvent(string kind) => _byEvent.TryGetValue(kind, out var rules) ? rules : _none;

    /// <summary>Gets the rules whose expressions reference a property.</summary>
    /// <param name="property">The property.</param>
    /// <returns>The rules.</returns>
    public IReadOnlyList<CompiledRule> ForProperty(PropertyPath property) => _byProperty.TryGetValue(property, out var rules) ? rules : _none;

    private static IEnumerable<string> KindsOf(RuleTrigger trigger)
    {
        var kinds = trigger switch
        {
            RuleTrigger.OnEvent e => e.Kinds.Concat(EndKinds(e.End)),
            RuleTrigger.OnCount c => c.Kinds.Concat(EndKinds(c.End)),
            RuleTrigger.OnSequence q => q.Steps.SelectMany(s => s.Kinds).Concat(EndKinds(q.End)),
            _ => [],
        };
        return kinds.Distinct(StringComparer.Ordinal);
    }

    private static IEnumerable<string> EndKinds(EndMode end) => end is EndMode.OnEvent e ? e.Kinds : [];

    private static void Add<TKey>(Dictionary<TKey, List<CompiledRule>> map, TKey key, CompiledRule rule)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = [];
        }

        list.Add(rule);
    }

    [GeneratedRegex(@"\bhealth\b")]
    private static partial Regex HealthReference();

    [GeneratedRegex(@"\bdevice\.overall\b")]
    private static partial Regex OverallReference();
}
