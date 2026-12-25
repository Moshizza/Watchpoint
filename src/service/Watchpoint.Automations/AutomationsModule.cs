using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations;

/// <summary>Registration of the automations module (spec AUT).</summary>
public static class AutomationsModule
{
    /// <summary>
    /// Registers the documents of automations, their checks and their publishing. Needs configuration, storage, model, registry, expressions,
    /// scheduling, identity and rights.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWatchpointAutomations(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddModuleStorage<AutomationsDbContext>(AutomationsDbContext.ModuleName, p => p.Add<AutomationsPostgresDbContext>("postgres"));
        services.AddSingleton<IAutomationStore, AutomationStore>();
        services.AddSingleton<SiteTypes>();
        services.AddSingleton<FlowCompiler>();
        services.AddSingleton<IdentityCheck>();
        services.AddSingleton<AutomationCalendars>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICalendarReferenceProvider, AutomationCalendars>(sp => sp.GetRequiredService<AutomationCalendars>()));
        services.AddSingleton<IConfigModuleDocuments, AutomationDocuments>();
        services.AddSingleton<IConfigApplier, AutomationApplier>();
        return services;
    }
}
