using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>The <c>Notify</c> actions of the rules, live or as a draft leaves them.</summary>
/// <param name="rules">The rules.</param>
internal sealed class RuleNotifyActions(AlarmRuleService rules) : IAlarmNotifyActions
{
    /// <inheritdoc />
    public IReadOnlyList<AlarmNotifyAction> List(IReadOnlyCollection<DraftEntry> draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var changed = draft.Where(e => e.Ref.Type == AlarmDocuments.RuleType).ToList();
        return
        [
            .. rules.List().Where(r => changed.TrueForAll(c => c.Ref.Id != r.Id.Value)).Concat(changed.Select(Read).OfType<AlarmRule>())
                .SelectMany(r => r.Actions.Where(a => a.Kind == AlarmActionKind.Notify).Select(a => new AlarmNotifyAction(r.Id, r.Name.Default, a.Parameters))),
        ];
    }

    private static AlarmRule? Read(DraftEntry entry)
    {
        if (entry.Operation == EntryOperation.Delete || entry.Content is not { } content)
        {
            return null;
        }

        try
        {
            return AlarmDocuments.ReadRule(entry.Ref.Id, entry.BaseVersion ?? 0, content);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Not a rule: its own validation says so.
            return null;
        }
    }
}
