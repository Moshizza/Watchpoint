using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Model.Internal;
using Watchpoint.Model.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Model;

/// <summary>Service registration extensions for Watchpoint.Model (spec MOD §3, §5.1).</summary>
public static class ModelModule
{
    /// <summary>Adds Watchpoint.Model services and registers the configuration-store context.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointModel(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IDocumentReader>(sp => DocumentReaderFactory.FromEmbeddedSchemas());
        services.TryAddSingleton<IValueValidator, ValueValidator>();
        services.TryAddSingleton<IStateSummaryEvaluator, StateSummaryEvaluator>();
        services.TryAddSingleton<ModelMetrics>();
        services.AddSingleton(new ApiTextType(typeof(SemVersion)));
        services.AddSingleton(new ApiObjectType(typeof(ParameterSchema)));

        // Register configuration storage for Model module
        services.AddModuleStorage<ModelDbContext>(
            ModelDbContext.ModuleName,
            providers => providers.Add<ModelPostgresDbContext>("postgres"));

        // Register standard library loader
        services.AddSingleton(sp =>
        {
            var reader = sp.GetRequiredService<IDocumentReader>();
            var logger = sp.GetRequiredService<ILogger<TypeCatalog>>();
            var loadedRes = StandardLibraryLoader.Load(reader, logger);
            if (!loadedRes.TryGetValue(out var loaded, out var err))
            {
                throw new InvalidOperationException($"Failed to load standard library: {err.MessageKey}");
            }

            return loaded;
        });

        services.AddSingleton<IStandardLibrary>(sp => sp.GetRequiredService<LoadedLibrary>());

        // Register TypeCatalog and expose ITypeCatalog and ITypeResources
        services.AddSingleton<TypeCatalog>();
        services.AddSingleton<ITypeCatalog>(sp => sp.GetRequiredService<TypeCatalog>());
        services.AddSingleton<ITypeResources, CurrentTypeResources>();
        services.AddSingleton<PersonalData>();

        return services;
    }

    /// <summary>
    /// Loads the stored package documents (MOD §5.1); the host calls it after the schema migrations, so that types whose
    /// package was removed stay resolvable.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static Task LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<TypeCatalog>().LoadStoredAsync(cancellationToken);
    }
}
