namespace Watchpoint.Alarms.Contracts;

/// <summary>A source of alarm rule templates (spec ALM §4.4): the standard library and packages provide them; a type names the ones it wants in <c>defaultAlarmRules</c>.</summary>
public interface IAlarmRuleTemplateSource
{
    /// <summary>Gets the templates: rules whose <see cref="AlarmRule.Key"/> is the template key, with <see cref="RuleScope.Types"/> set to the template's types.</summary>
    IReadOnlyList<AlarmRule> Templates { get; }
}
