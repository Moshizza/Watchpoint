using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal;
using Watchpoint.Synoptics.Internal.Storage;

namespace Watchpoint.Synoptics;

/// <summary>Registers synoptics (spec SYN).</summary>
public static class SynopticsModule
{
    /// <summary>
    /// Adds the plan documents. The registry, the type catalogue, the value validator, the expression compiler, the file store
    /// and configuration come from their modules.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="settings">The settings.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddWatchpointSynoptics(this IServiceCollection services, SynopticsSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(settings ?? new SynopticsSettings());
        services.AddModuleStorage<SynopticsDbContext>(SynopticsDbContext.ModuleName, providers => providers.Add<SynopticsPostgresDbContext>("postgres"));
        services.TryAddSingleton<ISynopticStore, SynopticStore>();
        services.TryAddSingleton(_ => new DocumentMigrator());
        services.TryAddSingleton<SynopticDocuments>();
        services.TryAddSingleton<DocumentValidator>();
        services.TryAddSingleton<SynopticObjectType>();
        services.TryAddSingleton<SmartSymbolObjectType>();
        services.AddSingleton<IConfigApplier, SynopticConfigApplier>();
        return services;
    }

    /// <summary>Makes plans and smart symbols configuration objects.</summary>
    /// <param name="services">The service provider.</param>
    public static void RegisterSynopticTypes(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var types = services.GetRequiredService<IConfigObjectTypeRegistry>();
        if (types.Find(SynopticTypes.Document) is null)
        {
            // Symbols before the plans that use them.
            types.Register(services.GetRequiredService<SmartSymbolObjectType>());
            types.Register(services.GetRequiredService<SynopticObjectType>());
        }
    }
}
