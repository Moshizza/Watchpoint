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
/// modified (a newer template is only flagged, <see cref="TemplateStates.Changed"/>), and a template whose rule a user deleted is dismissed: never
/// installed again. Runs at start (<see cref="InstallAsync"/>) and again, in the background, when devices or types change (<see cref="Request"/>).
/// </summary>
/// <param name="demand">The template keys the types of the site ask for.</param>
/// <param name="sources">The template sources.</param>
/// <param name="rules">The rule service.</param>
/// <param name="states">The template states.</param>
/// <param name="logger">The logger.</param>
internal sealed class TemplateInstaller(IDefaultRuleDemand demand, IEnumerable<IAlarmRuleTemplateSource> sources, AlarmRuleService rules, TemplateStates states,
    ILogger<TemplateInstaller> logger) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _requests = new();
    private Task _background = Task.CompletedTask;
    private bool _started;
    private bool _again;
    private bool _running;

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Gets the background installation in progress (tests wait for it).</summary>
    internal Task Background
    {
        get
        {
            lock (_requests)
            {
                return _background;
            }
        }
    }

    /// <summary>Installs the missing default rules.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The keys of the rules created.</returns>
    public async Task<IReadOnlyList<string>> InstallAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_requests)
            {
                _started = true;
            }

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

            var known = await states.GetAsync(ct).ConfigureAwait(false);
            var existing = rules.List();
            var created = new List<string>();
            foreach (var template in wanted.Values.OrderBy(t => t.Key, StringComparer.Ordinal))
            {
                var state = known.GetValueOrDefault(template.Key);
                var installed = existing.Any(r => r.TemplateKey == template.Key);
                if (installed ? state?.Hash is not null : state is { Dismissed: true } || existing.Any(r => r.Key == template.Key))
                {
                    continue;
                }

                var result = await rules.InstallAsync(template, ct).ConfigureAwait(false);
                if (result.TryGetValue(out var isNew, out _))
                {
                    if (isNew)
                    {
                        created.Add(template.Key);
                    }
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

    /// <summary>
    /// Asks for an installation in the background, after devices or types changed: requests while one runs make one more run. Ignored before the
    /// start-up installation (the rules are not loaded yet).
    /// </summary>
    public void Request()
    {
        lock (_requests)
        {
            if (!_started)
            {
                return;
            }

            if (_running)
            {
                _again = true;
                return;
            }

            _running = true;
            _background = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            try
            {
                await InstallAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AlarmsLog.TemplateInstallFailed(logger, ex);
            }

            lock (_requests)
            {
                if (!_again)
                {
                    _running = false;
                    return;
                }

                _again = false;
            }
        }
    }
}

/// <summary>Runs the <see cref="TemplateInstaller"/> again when the registry or the type catalogue change (a first device of a type, new types).</summary>
/// <param name="installer">The installer.</param>
/// <param name="registry">The registry.</param>
/// <param name="catalog">The type catalogue.</param>
/// <param name="sources">The template sources.</param>
internal sealed class TemplateInstallTrigger(TemplateInstaller installer, IRegistryReader registry, ITypeCatalog catalog, IEnumerable<IAlarmRuleTemplateSource> sources) : Microsoft.Extensions.Hosting.IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        registry.Changed += OnRegistryChanged;
        catalog.Changed += OnCatalogChanged;
        foreach (var source in sources)
        {
            source.Changed += OnTemplatesChanged;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        registry.Changed -= OnRegistryChanged;
        catalog.Changed -= OnCatalogChanged;
        foreach (var source in sources)
        {
            source.Changed -= OnTemplatesChanged;
        }

        return Task.CompletedTask;
    }

    private void OnTemplatesChanged(object? sender, EventArgs e) => installer.Request();

    private void OnRegistryChanged(object? sender, RegistryChangedEventArgs e) => installer.Request();

    private void OnCatalogChanged(object? sender, CatalogChangedEventArgs e) => installer.Request();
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
