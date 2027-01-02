namespace Watchpoint.Alarms.Contracts;

/// <summary>A source of alarm rule templates (spec ALM §4.4): the standard library and packages provide them; a type names the ones it wants in <c>defaultAlarmRules</c>.</summary>
public interface IAlarmRuleTemplateSource
{
    /// <summary>Gets the templates: rules whose <see cref="AlarmRule.Key"/> is the template key, with <see cref="RuleScope.Types"/> set to the template's types.</summary>
    IReadOnlyList<AlarmRule> Templates { get; }

    /// <summary>Raised when the templates are others than before (a package came or went). A source that never changes need not have it.</summary>
    event EventHandler? Changed
    {
        add { }
        remove { }
    }
}
