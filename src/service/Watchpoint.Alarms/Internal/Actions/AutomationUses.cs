using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>The rules and procedures that start automations, as a draft leaves them.</summary>
/// <param name="rules">The rules.</param>
/// <param name="procedures">The procedures.</param>
internal sealed class AutomationUses(AlarmRuleService rules, ProcedureService procedures) : IAlarmAutomationUses
{
    /// <inheritdoc />
    public IReadOnlyList<AlarmAutomationUse> UsesOf(AutomationId automation, IDraftView draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        List<AlarmAutomationUse> uses = [];
        foreach (var rule in After(rules.List(), r => r.Id.Value, AlarmDocuments.RuleType, AlarmDocuments.ReadRule, draft))
        {
            var use = new ObjectUse(AlarmDocuments.RuleType, rule.Id.Value, rule.Name.Default, AlarmPermissions.ConfigView);
            foreach (var action in rule.Actions.Where(a => a.Kind == AlarmActionKind.Automation))
            {
                if (AlarmActionParameters.ParseAutomation(action.Parameters, out var start) is null && start.Automation == automation)
                {
                    uses.Add(new AlarmAutomationUse(use, start.Parameters, ByHand: false));
                }
            }
        }

        foreach (var procedure in After(procedures.List(), p => p.Id.Value, AlarmDocuments.ProcedureType, AlarmDocuments.ReadProcedure, draft))
        {
            var use = new ObjectUse(AlarmDocuments.ProcedureType, procedure.Id.Value, procedure.Name.Default, AlarmPermissions.ConfigView);
            foreach (var step in procedure.Steps)
            {
                if (step is { Kind: ProcedureStepKind.Action, Parameters: { ValueKind: JsonValueKind.Object } p } && p.TryGetProperty("automation", out var named)
                    && named.ValueKind == JsonValueKind.String && Guid.TryParse(named.GetString(), out var id) && id == automation.Value)
                {
                    uses.Add(new AlarmAutomationUse(use, p.TryGetProperty("parameters", out var given) ? given : null, ByHand: true));
                }
            }
        }

        return uses;
    }

    /// <summary>The objects of a type after a draft. One that cannot be read is left out: its own check says so.</summary>
    private static IEnumerable<T> After<T>(IReadOnlyList<T> live, Func<T, Guid> idOf, string type, Func<Guid, long, JsonElement, T> read, IDraftView draft)
        where T : class
    {
        var entries = draft.Entries.Where(e => e.Ref.Type == type).ToList();
        var touched = entries.Select(e => e.Ref.Id).ToHashSet();
        return live.Where(o => !touched.Contains(idOf(o)))
            .Concat(entries.Select(e => e.Operation != EntryOperation.Delete && e.Content is { } content ? Read(e.Ref.Id, content) : null).OfType<T>());

        T? Read(Guid id, JsonElement content)
        {
            try
            {
                return read(id, 0, content);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
