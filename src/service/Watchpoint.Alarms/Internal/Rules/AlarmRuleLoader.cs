using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>Loads the stored rules into the engine at start, installs the default rules of the device types, and restores the priority bands.</summary>
/// <param name="rules">The rule service.</param>
/// <param name="installer">The template installer.</param>
/// <param name="store">The store.</param>
/// <param name="bands">The priority bands.</param>
/// <param name="logger">The logger.</param>
/// <param name="procedures">The procedures, loaded before the rules.</param>
internal sealed class AlarmRuleLoader(AlarmRuleService rules, TemplateInstaller installer, IAlarmRuleStore store, Service.PriorityBands bands, ILogger<AlarmRuleLoader> logger,
    Procedures.ProcedureService? procedures = null)
{
    /// <summary>Loads the rules and installs the default rules of the device types.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReadAsync(cancellationToken).ConfigureAwait(false);
        var checking = string.Join(", ", rules.CheckingCapabilities);
        if (checking.Length > 0)
        {
            AlarmsLog.RulesCheckCapabilities(logger, checking);
        }

        await installer.InstallAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads everything stored and puts it in force: at start, and when another node changed it (STO §7.4).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task ReadAsync(CancellationToken ct)
    {
        await bands.LoadAsync(store, ct).ConfigureAwait(false);

        // Procedures first: rules that name one compile only when it exists.
        if (procedures is not null)
        {
            await procedures.LoadAsync(ct).ConfigureAwait(false);
        }

        foreach (var (rule, problems) in await rules.LoadAsync(ct).ConfigureAwait(false))
        {
            var codes = string.Join(',', problems.Select(p => p.Code));
            if (problems.All(p => p.Code is Contracts.AlarmErrors.RuleTypesLeftOut or Contracts.AlarmErrors.RuleAttributesUnchecked))
            {
                AlarmsLog.RuleRuns(logger, rules, rule, problems);
            }
            else if (rules.GoesOnAsBefore(rule))
            {
                AlarmsLog.RuleGoesOn(logger, rule.Value, codes);
            }
            else
            {
                AlarmsLog.RuleNotCompiled(logger, rule.Value, codes);
            }
        }
    }
}
