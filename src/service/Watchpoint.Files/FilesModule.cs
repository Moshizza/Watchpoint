using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Files;

/// <summary>Service registration of the file store (spec FIL).</summary>
public static class FilesModule
{
    /// <summary>Adds the file store; settings come from the <c>Files</c> section.</summary>
    /// <param name="services">The services; needs the storage module.</param>
    /// <param name="configuration">The configuration root.</param>
    /// <param name="directory">The blob folder of this node.</param>
    /// <param name="node">This node.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException">A setting is out of range.</exception>
    public static IServiceCollection AddWatchpointFiles(this IServiceCollection services, IConfiguration configuration, string directory, NodeId node)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var settings = ReadSettings(configuration.GetSection("Files"), Path.GetFullPath(directory), node);
        services.AddModuleStorage<FilesDbContext>(FilesDbContext.ModuleName, providers => providers.Add<FilesPostgresDbContext>("postgres"));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(settings);
        services.TryAddSingleton<IDiskSpace, DriveDiskSpace>();
        services.TryAddSingleton(sp => new LocalBlobStore(settings.Directory, sp.GetRequiredService<IDiskSpace>(), settings.MinFreeBytes));
        services.TryAddSingleton<IFileCategories, FileCategories>();
        services.TryAddSingleton<IFileReplicator, NoopReplicator>();
        services.TryAddSingleton<FileStore>();
        services.TryAddSingleton<IFileStore>(sp => sp.GetRequiredService<FileStore>());
        services.TryAddSingleton<IFileReferences>(sp => sp.GetRequiredService<FileStore>());
        return services;
    }

    /// <summary>Removes the temporary files of uploads that a crash cut off; the host calls it before anything uploads.</summary>
    /// <param name="services">The node service provider.</param>
    public static void CleanUnfinished(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var logger = services.GetRequiredService<ILogger<FileStore>>();
        var removed = services.GetRequiredService<LocalBlobStore>().CleanTemp();
        if (removed > 0)
        {
            FilesLog.UnfinishedRemoved(logger, removed);
        }
    }

    private static FilesSettings ReadSettings(IConfigurationSection section, string directory, NodeId node)
    {
        var minFree = Bytes(section, "MinFreeBytes") ?? FilesSettings.DefaultMinFreeBytes;
        var quotas = section.GetSection("Quotas").GetChildren()
            .ToDictionary(c => c.Key, c => Bytes(section.GetSection("Quotas"), c.Key)!.Value, StringComparer.Ordinal);
        return new FilesSettings(directory, node, minFree, quotas);
    }

    private static long? Bytes(IConfigurationSection section, string key)
    {
        if (section[key] is not { } text)
        {
            return null;
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"{section.Path}:{key} must be a number of bytes, 0 or more.");
    }
}
