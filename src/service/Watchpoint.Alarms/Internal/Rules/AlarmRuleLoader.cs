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
    /// <summary>Loads the rules.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await store.GetSettingAsync(Service.PriorityBands.SettingKey, cancellationToken).ConfigureAwait(false) is { } json)
        {
            bands.TryLoad(json);
        }

        if (await store.GetSettingAsync(Service.PriorityBands.VersionKey, cancellationToken).ConfigureAwait(false) is { } version
            && long.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            bands.SetVersion(number);
        }

        // Procedures first: rules that name one compile only when it exists.
        if (procedures is not null)
        {
            await procedures.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var (rule, problems) in await rules.LoadAsync(cancellationToken).ConfigureAwait(false))
        {
            var codes = string.Join(',', problems.Select(p => p.Code));
            if (problems.All(p => p.Code == Contracts.AlarmErrors.RuleTypesLeftOut))
            {
                AlarmsLog.RuleHasProblem(logger, rule.Value, codes);
            }
            else
            {
                AlarmsLog.RuleNotCompiled(logger, rule.Value, codes);
            }
        }

        await installer.InstallAsync(cancellationToken).ConfigureAwait(false);
    }
}
