using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal;
using Watchpoint.Synoptics.Internal.Backgrounds;
using Watchpoint.Synoptics.Internal.Live;
using Watchpoint.Synoptics.Internal.Reading;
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
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Watchpoint.Api.Contracts.IFrameSources, WebPageSources>());
        services.AddModuleStorage<SynopticsDbContext>(SynopticsDbContext.ModuleName, providers => providers.Add<SynopticsPostgresDbContext>("postgres"));
        services.TryAddSingleton<ISynopticStore, SynopticStore>();
        services.TryAddSingleton(_ => new DocumentMigrator());
        services.TryAddSingleton<SynopticDocuments>();
        services.TryAddSingleton<DocumentValidator>();
        services.TryAddSingleton<SynopticObjectType>();
        services.TryAddSingleton<SmartSymbolObjectType>();
        services.AddSingleton<IConfigApplier, SynopticConfigApplier>();
        services.TryAddSingleton<ISights, RightsSights>();
        services.TryAddSingleton<PlanOpening>();
        services.TryAddSingleton<PlanFileAccess>();
        services.TryAddSingleton<PlanIndex>();
        services.TryAddSingleton<SynopticReader>();
        services.TryAddSingleton<BackgroundService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileValidator, TileArchiveValidator>());
        services.TryAddSingleton<ThumbnailBuilder>();
        services.TryAddSingleton<TileReader>();
        services.TryAddSingleton<SymbolLibrary>();

        // The plans of an open viewer follow publishes of every node and the registry (SYN §7.4).
        services.TryAddSingleton<PlanChanges>();
        services.AddLiveTopic<SynopticsTopic>();
        services.AddConfigurationPart(ConfigurationParts.Synoptics, (sp, _) =>
        {
            sp.GetRequiredService<PlanChanges>().Published();
            return Task.CompletedTask;
        });
        foreach (var category in (string[])[SynopticTypes.PlanCategory, SynopticTypes.SymbolCategory, SynopticTypes.TilesCategory])
        {
            services.AddSingleton<IFileAccessPolicy>(sp => new PlanFilePolicy(category, sp.GetRequiredService<PlanFileAccess>(), sp.GetRequiredService<ISights>()));
        }
        return services;
    }

    /// <summary>Registers the file categories of synoptics (FIL §4).</summary>
    /// <param name="services">The service provider.</param>
    public static void RegisterFileCategories(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var categories = services.GetRequiredService<IFileCategories>();
        categories.Register(new FileCategory(SynopticTypes.PlanCategory, SynopticConfigApplier.OwnerModule, 50L * 1024 * 1024,
            new HashSet<string>(StringComparer.Ordinal) { "image/png", "image/jpeg", "image/svg+xml", "application/pdf" }));
        categories.Register(new FileCategory(SynopticTypes.SymbolCategory, SynopticConfigApplier.OwnerModule, 1024 * 1024,
            new HashSet<string>(StringComparer.Ordinal) { "image/svg+xml", "image/png" }));
        categories.Register(new FileCategory(SynopticTypes.TilesCategory, SynopticConfigApplier.OwnerModule, 1024L * 1024 * 1024,
            new HashSet<string>(StringComparer.Ordinal) { TileArchive.ContentType }));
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
