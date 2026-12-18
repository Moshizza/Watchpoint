using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.ContractTests.Alarms;

/// <summary>Alarm rules saved through the real rule service, and waits on the alarms ALM raises.</summary>
internal static class AlarmSteps
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A rule with every default, for one device's state or events.</summary>
    public static AlarmRule Rule(string key, RuleScope scope, RuleTrigger trigger) => new()
    {
        Id = AlarmRuleId.New(),
        Key = key,
        Name = LocalizedName.Of(key),
        Scope = scope,
        Trigger = trigger,
        Priority = 300,
        Lifecycle = new LifecyclePolicy(),
    };

    public static async Task<AlarmRule> SaveAsync(ContractNode node, AlarmRule rule)
    {
        var service = node.Get<AlarmRuleService>();
        var saved = await service.SaveAsync(rule, create: true, Ct);
        saved.IsSuccess.ShouldBeTrue(saved.IsSuccess ? null
            : $"{saved.Error.Code.Value}: {string.Join(", ", service.Validate(rule).Problems.Select(p => $"{p.Code} at {p.Path}"))}");
        return saved.Value;
    }

    /// <summary>The active alarms (every state but closed) ALM holds now.</summary>
    public static IReadOnlyList<Alarm> Active(ContractNode node) => node.Get<IAlarmQuery>().GetActive(AlarmFilter.All, EverythingScope.Instance);

    public static Task<Alarm> UntilAsync(ContractNode node, Func<Alarm, bool> match, string because) =>
        Eventually.UntilAsync(() => Active(node).FirstOrDefault(match), TestTimeouts.Container, because, ct: Ct);

    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
