using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>
/// Installs the default rules of the device types (spec ALM §4.4): for every template named in a type's <c>defaultAlarmRules</c> whose type has a
/// device in the registry (system templates always), exactly one site rule with that <see cref="AlarmRule.TemplateKey"/> exists. Existing rules are never
/// modified, and a rule the user deleted comes back only when the template is installed again for a type that was not seen before.
/// </summary>
/// <param name="demand">The template keys the types of the site ask for.</param>
/// <param name="sources">The template sources.</param>
/// <param name="rules">The rule service.</param>
/// <param name="logger">The logger.</param>
internal sealed class TemplateInstaller(IDefaultRuleDemand demand, IEnumerable<IAlarmRuleTemplateSource> sources, AlarmRuleService rules, ILogger<TemplateInstaller> logger)
    : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Installs the missing default rules.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The keys of the rules created.</returns>
    public async Task<IReadOnlyList<string>> InstallAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var templates = sources.SelectMany(s => s.Templates).GroupBy(t => t.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var wanted = new Dictionary<string, AlarmRule>(StringComparer.Ordinal);
            foreach (var template in templates.Values.Where(t => t.Scope.System))
            {
                wanted[template.Key] = template;
            }

            foreach (var key in demand.TemplateKeys())
            {
                if (templates.TryGetValue(key, out var template))
                {
                    wanted[key] = template;
                }
            }

            var existing = rules.List();
            var created = new List<string>();
            foreach (var template in wanted.Values.OrderBy(t => t.Key, StringComparer.Ordinal))
            {
                if (existing.Any(r => r.TemplateKey == template.Key || r.Key == template.Key))
                {
                    continue;
                }

                var result = await rules.SaveAsync(template with { TemplateKey = template.Key, Enabled = true }, create: true, ct).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    created.Add(template.Key);
                }
                else
                {
                    AlarmsLog.TemplateInvalid(logger, template.Key, result.Error.Code.Value);
                }
            }

            return created;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>The default-rule template keys asked for by the device types that have at least one device in the registry.</summary>
internal interface IDefaultRuleDemand
{
    /// <summary>Gets the template keys.</summary>
    /// <returns>The keys.</returns>
    IReadOnlyList<string> TemplateKeys();
}

/// <summary><see cref="IDefaultRuleDemand"/> over the type catalogue and the registry.</summary>
/// <param name="catalog">The type catalogue.</param>
/// <param name="registry">The registry.</param>
internal sealed class SiteDefaultRuleDemand(ITypeCatalog catalog, IRegistryReader registry) : IDefaultRuleDemand
{
    /// <inheritdoc />
    public IReadOnlyList<string> TemplateKeys() =>
        [.. catalog.List(new TypeQuery(Role: TypeRole.Device))
            .Where(t => t.DefaultAlarmRules.Count > 0 && HasDevice(t))
            .SelectMany(t => t.DefaultAlarmRules)
            .Distinct(StringComparer.Ordinal)];

    private bool HasDevice(DeviceTypeDefinition type) => registry.QueryDevices(new DeviceQuery(Types: [type.Ref.Id]), new PageRequest(1)).Items.Count > 0;
}
