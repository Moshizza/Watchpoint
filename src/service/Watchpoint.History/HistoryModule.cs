using System.Globalization;
using System.Xml;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal;
using Watchpoint.History.Internal.Configuration;
using Watchpoint.History.Internal.Lag;
using Watchpoint.History.Internal.Policies;
using Watchpoint.History.Internal.Queries;
using Watchpoint.History.Internal.Storage;
using Watchpoint.History.Internal.Writers;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History;

/// <summary>Service registration of the history module (spec HIS §3).</summary>
public static class HistoryModule
{
    /// <summary>
    /// Adds history: the writers (a hosted service running the five durable consumers), the policy resolver, the optional periodic
    /// sampler (when an <see cref="IPeriodicPropertySource"/> is registered), the history store of the configured provider and
    /// <see cref="IHistoryQueries"/>. Settings come from the <c>History</c> section.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration root.</param>
    /// <param name="nodeId">The id of this node.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException">A setting is out of range.</exception>
    public static IServiceCollection AddWatchpointHistory(this IServiceCollection services, IConfiguration configuration, Guid nodeId)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        return services.AddHistory(ReadSettings(configuration) with { NodeId = nodeId });
    }

    internal static IServiceCollection AddHistory(this IServiceCollection services, HistorySettings settings)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(settings);
        services.AddSingleton<HistoryMetrics>();
        services.AddSingleton<IHistoryStore>(sp => new LazyHistoryStore(() =>
        {
            var connections = sp.GetRequiredService<IStoreConnectionFactory>();
            return connections.GetProvider(StoreKind.History).CreateHistoryStore(connections.GetDatabase(StoreKind.History));
        }, sp.GetRequiredService<HistoryConfigStore>()));
        services.AddSingleton<IHistoryEnrichment, RegistryHistoryEnrichment>();
        services.AddSingleton<IHistoryTagKeys, RegistryHistoryTagKeys>();
        services.AddSingleton(_ => new LastStoredCache(settings.LastStoredCacheSize));
        services.AddSingleton<HistoryConfigSignal>();
        services.AddSingleton<PolicyResolver>();
        services.AddSingleton<LagMonitor>();
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>(); // a cluster replaces it
        services.AddSingleton<ConsumerRunner>();
        services.AddSingleton<Internal.Gaps.GapRecorder>();
        services.AddSingleton<Internal.Gaps.RecordingWatch>();
        services.AddSingleton<HistoryWriters>();
        services.AddHttpContextAccessor();
        services.AddSingleton<HistoryQueries>();
        services.AddSingleton<IHistoryQueries>(sp => sp.GetRequiredService<HistoryQueries>());
        services.AddSingleton<IKnownValues>(sp => sp.GetRequiredService<HistoryQueries>());
        services.AddSingleton<HistorySeriesReader>();
        services.AddSingleton<IPropertyHistory>(sp => sp.GetRequiredService<HistorySeriesReader>());
        services.AddSingleton<Internal.Retention.HistoryPassLog>();
        services.AddSingleton<IHistoryMaintenance, Internal.Retention.HistoryMaintenance>();
        services.AddLoggingAuditSink(); // AUD replaces it
        services.AddSingleton<Internal.Privacy.PersonalFields>();
        services.AddSingleton<Internal.Privacy.PseudonymKeys>();
        services.AddSingleton<Internal.Privacy.PersonalDataLimit>();
        services.AddSingleton<IPersonalDataLimit>(sp => sp.GetRequiredService<Internal.Privacy.PersonalDataLimit>());
        services.AddSingleton<Internal.Privacy.PrivacyPurger>();
        services.AddSingleton<Internal.Archive.HistoryArchiver>();
        services.AddSingleton<IHistoryPrivacy, Internal.Privacy.HistoryPrivacy>();
        services.AddHostedService<HistoryService>();

        // Configuration (CFG §4, §7.1): the history.* documents and their applier, in the configuration database.
        services.AddModuleStorage<HistoryConfigDbContext>(HistoryConfigDbContext.ModuleName, p => p.Add<HistoryConfigPostgresDbContext>("postgres"));
        services.AddSingleton<HistorySchemaGate>();
        services.AddSingleton<HistoryConfigStore>();
        services.AddSingleton<HistoryConfigDocuments>();
        services.AddSingleton<IConfigModuleDocuments>(sp => sp.GetRequiredService<HistoryConfigDocuments>());
        services.AddSingleton<IConfigApplier, HistoryConfigApplier>();

        // The service reads both at once, and again until it succeeds.
        services.AddConfigurationPart(ConfigurationParts.History, (sp, _) =>
        {
            var signal = sp.GetRequiredService<HistoryConfigSignal>();
            signal.PoliciesChanged();
            signal.RetentionChanged();
            return Task.CompletedTask;
        });
        return services;
    }

    /// <summary>
    /// Lets the history service start. The host calls it once the schema migrations have run: the retention and the policy overrides are
    /// read from tables they create, and the next retention pass would be a day later.
    /// </summary>
    /// <param name="services">The service provider.</param>
    public static void SchemaMigrated(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<HistorySchemaGate>().Open();
    }

    internal static HistorySettings ReadSettings(IConfiguration configuration)
    {
        var section = configuration.GetSection(HistorySettings.SectionName);
        var settings = new HistorySettings();
        List<string> problems = [];
        if (section["BatchSize"] is { } batch)
        {
            if (int.TryParse(batch, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size is >= 1 and <= 10_000)
            {
                settings = settings with { BatchSize = size };
            }
            else
            {
                problems.Add($"History:BatchSize '{batch}' must be a number from 1 to 10000.");
            }
        }

        settings = settings with
        {
            LagWarning = Duration(section, "LagWarning", settings.LagWarning, TimeSpan.FromSeconds(1), TimeSpan.FromDays(1), problems),
            WebQueryTimeout = Duration(section, "WebQueryTimeout", settings.WebQueryTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10), problems),
            QueryTimeout = Duration(section, "QueryTimeout", settings.QueryTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10), problems),
        };
        settings = settings with { ArchivePath = ArchivePath(section.GetSection("Archive"), problems) };
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(' ', problems));
        }

        return settings;
    }

    private static string? ArchivePath(IConfigurationSection section, List<string> problems)
    {
        var enabled = false;
        if (section["Enabled"] is { Length: > 0 } text && !bool.TryParse(text, out enabled))
        {
            problems.Add($"History:Archive:Enabled '{text}' must be true or false.");
        }

        if (!enabled)
        {
            return null;
        }

        var path = section["Path"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            problems.Add($"History:Archive:Path '{path}' must be the full path of a folder.");
            return null;
        }

        return path;
    }

    private static TimeSpan Duration(IConfigurationSection section, string name, TimeSpan fallback, TimeSpan min, TimeSpan max, List<string> problems)
    {
        if (section[name] is not { } text)
        {
            return fallback;
        }

        try
        {
            var value = XmlConvert.ToTimeSpan(text);
            if (value >= min && value <= max)
            {
                return value;
            }
        }
        catch (FormatException)
        {
            // Reported below.
        }

        problems.Add($"History:{name} '{text}' must be an ISO 8601 duration from {XmlConvert.ToString(min)} to {XmlConvert.ToString(max)}.");
        return fallback;
    }
}
