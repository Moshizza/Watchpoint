using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Integrations.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>The alarm rule templates of the active packages (spec ALM §4.4).</summary>
/// <param name="packages">The package catalogue, when the integrations module is loaded.</param>
internal sealed class PackageRuleTemplates(IPackageCatalog? packages) : IAlarmRuleTemplateSource
{
    private readonly Dictionary<EventHandler, EventHandler<PackageChangedEventArgs>> _handlers = [];

    /// <inheritdoc />
    public event EventHandler? Changed
    {
        add
        {
            if (packages is not null && value is not null)
            {
                packages.Changed += _handlers[value] = (sender, _) => value(sender, EventArgs.Empty);
            }
        }

        remove
        {
            if (packages is not null && value is not null && _handlers.Remove(value, out var handler))
            {
                packages.Changed -= handler;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>Each was read when its package was verified (<see cref="PackageRuleCheck"/>).</remarks>
    public IReadOnlyList<AlarmRule> Templates => [.. (packages?.ListRuleTemplates() ?? []).Select(t => AlarmRuleTemplates.Parse(t.Document.GetRawText()))];
}

/// <summary>Refuses a package with an alarm rule template the alarms cannot read.</summary>
internal sealed class PackageRuleCheck : IPackageRuleCheck
{
    /// <inheritdoc />
    public string? WhyUnusable(JsonElement document) => AlarmRuleTemplates.WhyUnusableInPackage(document.GetRawText());
}
