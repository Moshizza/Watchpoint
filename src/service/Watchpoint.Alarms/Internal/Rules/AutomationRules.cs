using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>
/// The rules of the alarms that automations and scripts raise (spec ALM §7.4). They are part of the service, not of the site: nothing triggers them, nobody edits
/// them, and an alarm of theirs is not closed because its rule is gone.
/// </summary>
internal static class AutomationRules
{
    /// <summary>
    /// A <c>raiseAlarm</c> step: a new alarm each time. Nothing ends its condition, so it can be closed once it is acknowledged.
    /// </summary>
    public static readonly AlarmRule Raised = Rule("0198c0de-0a1e-7000-8000-000000000001", "automation.raised", new LifecyclePolicy(AllowCloseWhileActive: true, Repeat: RepeatBehaviour.NewAlarm), new EndMode.Manual(), null);

    /// <summary>An automation with the failure policy <c>stopAndAlarm</c> failed: over at once, so that to acknowledge it is enough; counted while it is open.</summary>
    public static readonly AlarmRule Failed = Rule("0198c0de-0a1e-7000-8000-000000000002", "automation.failed", new LifecyclePolicy(), new EndMode.Immediate(), "alarms.automationFailed");

    /// <summary>What a script raises: as for an automation. Its alarms show the key of their script, see <see cref="AutomationAlarm.ScriptRule"/>.</summary>
    public static readonly AlarmRule ByScript = Rule("0198c0de-0a1e-7000-8000-000000000003", "script.raised", Raised.Lifecycle, new EndMode.Manual(), null);

    /// <summary>Gets all of them.</summary>
    public static IReadOnlyList<AlarmRule> All { get; } = [Raised, Failed, ByScript];

    /// <summary>Finds one of them.</summary>
    /// <param name="id">The rule.</param>
    /// <returns>The rule, or <see langword="null"/>.</returns>
    public static AlarmRule? Find(AlarmRuleId id) => All.FirstOrDefault(r => r.Id == id);

    private static AlarmRule Rule(string id, string key, LifecyclePolicy policy, EndMode end, string? title) => new()
    {
        Id = AlarmRuleId.From(Guid.Parse(id)),
        Key = key,
        Name = LocalizedName.Of(key),
        Scope = new RuleScope(System: true),
        Trigger = new RuleTrigger.OnEvent([], null, end),
        Priority = 500,
        Lifecycle = policy,
        Display = new AlarmDisplay(TitleKey: title),
    };
}
