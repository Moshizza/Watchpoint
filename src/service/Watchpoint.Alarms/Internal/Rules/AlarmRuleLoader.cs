using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>Loads the stored rules into the engine at start, installs the default rules of the device types, and restores the priority bands.</summary>
/// <param name="rules">The rule service.</param>
/// <param name="installer">The template installer.</param>
/// <param name="store">The store.</param>
/// <param name="bands">The priority bands.</param>
/// <param name="logger">The logger.</param>
internal sealed class AlarmRuleLoader(AlarmRuleService rules, TemplateInstaller installer, IAlarmRuleStore store, Service.PriorityBands bands, ILogger<AlarmRuleLoader> logger) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await store.GetSettingAsync(Service.PriorityBands.SettingKey, cancellationToken).ConfigureAwait(false) is { } json)
        {
            bands.TryLoad(json);
        }

        foreach (var (rule, problems) in await rules.LoadAsync(cancellationToken).ConfigureAwait(false))
        {
            AlarmsLog.RuleNotCompiled(logger, rule.Value, string.Join(',', problems.Select(p => p.Code)));
        }

        await installer.InstallAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
