using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>The kinds of system events the alarm rules name: in the trigger, in its steps, and in what ends the alarm.</summary>
/// <param name="rules">The rules.</param>
internal sealed class RuleEventKinds(AlarmRuleService rules) : IEventKindUses
{
    /// <summary>How a rule names a system event.</summary>
    public const string SystemPrefix = "sysevent:";

    /// <summary>How a rule names an event of a script.</summary>
    public const string ScriptPrefix = SystemPrefix + IScriptEventCatalogue.Prefix;

    /// <inheritdoc />
    public IReadOnlyList<ObjectUse> UsersOf(IReadOnlySet<string> kinds, IReadOnlyCollection<DraftEntry> draft)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        ArgumentNullException.ThrowIfNull(draft);
        var touched = draft.Where(e => e.Ref.Type == AlarmDocuments.RuleType).Select(e => e.Ref.Id).ToHashSet();
        return [.. rules.List().Where(r => !touched.Contains(r.Id.Value) && Of(r.Trigger).Any(k => k.StartsWith(SystemPrefix, StringComparison.Ordinal) && kinds.Contains(k[SystemPrefix.Length..])))
            .Select(r => new ObjectUse(AlarmDocuments.RuleType, r.Id.Value, r.Name.Default, AlarmPermissions.ConfigView))];
    }

    /// <summary>Every kind of event a trigger names.</summary>
    /// <param name="trigger">The trigger.</param>
    /// <returns>The kinds.</returns>
    public static IEnumerable<string> Of(RuleTrigger trigger) => trigger switch
    {
        RuleTrigger.OnEvent e => e.Kinds.Concat(Of(e.End)),
        RuleTrigger.OnCount c => c.Kinds.Concat(Of(c.End)),
        RuleTrigger.OnSequence s => s.Steps.SelectMany(p => p.Kinds).Concat(Of(s.End)),
        _ => [],
    };

    private static IReadOnlyList<string> Of(EndMode end) => end is EndMode.OnEvent e ? e.Kinds : [];
}

/// <summary>The site as it is once a draft is published: with the events that scripts declare then.</summary>
internal sealed class DraftRuleEnvironment(IRuleEnvironment site, Func<string, bool> scriptEvent) : IRuleEnvironment
{
    /// <inheritdoc />
    public IReadOnlySet<string> Calendars => site.Calendars;

    /// <inheritdoc />
    public IReadOnlyList<DeviceTypeDefinition> TypesInScope(RuleScope scope) => site.TypesInScope(scope);

    /// <inheritdoc />
    public bool TryGetEvent(string kind, IReadOnlyList<DeviceTypeDefinition> types, out EventDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (!kind.StartsWith(RuleEventKinds.ScriptPrefix, StringComparison.Ordinal))
        {
            return site.TryGetEvent(kind, types, out definition);
        }

        definition = null;
        return scriptEvent(kind[RuleEventKinds.SystemPrefix.Length..]);
    }

    /// <inheritdoc />
    public bool ProcedureExists(ProcedureId id) => site.ProcedureExists(id);
}

/// <summary>Compiles the rules again when the scripts declare other events: a rule published together with its script runs as soon as the event exists.</summary>
/// <param name="rules">The rules.</param>
/// <param name="events">The events of the scripts.</param>
/// <param name="logger">The logger.</param>
internal sealed class RuleEventKindTrigger(AlarmRuleService rules, IScriptEventCatalogue events, ILogger<RuleEventKindTrigger> logger) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        events.Changed += OnChanged;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        events.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(object? sender, EventArgs e) => _ = RecompileAsync();

    private async Task RecompileAsync()
    {
        try
        {
            await rules.EventKindsChangedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AlarmsLog.EventKindRecompileFailed(logger, ex);
        }
    }
}
