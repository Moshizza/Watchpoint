using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal;
using Watchpoint.Files.Internal.Access;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Copies;
using Watchpoint.Files.Internal.Http;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Files.Internal.Scanning;
using Watchpoint.Files.Internal.Signing;
using Watchpoint.Files.Internal.Storage;
using Watchpoint.Files.Internal.Uploads;
using Watchpoint.Files.Internal.Validation;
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
        services.TryAddSingleton(sp => sp.GetService<IFileTransport>() is null ? null! : ActivatorUtilities.CreateInstance<FileCopies>(sp));
        services.TryAddSingleton<IFileReplicator>(sp => (IFileReplicator?)sp.GetService<FileCopies>() ?? new NoopReplicator());
        services.AddHostedService<FileCopyService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileValidator, ImageValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileValidator, SvgSanitizer>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFileValidator, PdfValidator>());
        services.TryAddSingleton(Scanner(configuration.GetSection("Files")));
        services.AddLoggingAuditSink();
        services.TryAddSingleton<FileStore>();
        services.TryAddSingleton<IFileStore>(sp => sp.GetRequiredService<FileStore>());
        services.TryAddSingleton<IFileReferences>(sp => sp.GetRequiredService<FileStore>());
        services.TryAddSingleton<IFileStatistics>(sp => sp.GetRequiredService<FileStore>());
        services.TryAddSingleton<FileStoreStatus>();
        services.TryAddSingleton<StoreIdentity>();
        services.TryAddSingleton<FileGarbageCollector>();
        services.TryAddSingleton<FileIntegrityCheck>();
        services.AddHostedService<FileLifecycleService>();
        services.TryAddSingleton<FilesMetrics>();
        services.TryAddSingleton<DownloadAudit>();
        services.TryAddSingleton<DownloadTickets>();
        services.TryAddSingleton<DownloadUsers>();
        services.TryAddSingleton<FileAccessControl>();
        services.TryAddSingleton<IFileTransfer, FileTransfer>();
        services.TryAddSingleton<UrlSigner>();
        services.TryAddSingleton<FileUrlService>();
        services.TryAddSingleton<IFileUrls>(sp => sp.GetRequiredService<FileUrlService>());
        services.TryAddSingleton<UploadSessionService>();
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

    /// <summary>Lets completions that a restart cut off be asked again; needs the schema.</summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public static Task ReopenUploadsAsync(IServiceProvider services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<UploadSessionService>().ReopenAsync(ct);
    }

    /// <summary>
    /// Ties an empty directory to the database, or reports that the two do not belong together; before anything uploads.
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public static Task CheckStoreAsync(IServiceProvider services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<StoreIdentity>().CheckAsync(ct);
    }

    /// <summary>Lets this node copy files from and to the others, after the other steps of the start; nothing on a single node.</summary>
    /// <param name="services">The node service provider.</param>
    public static void StartCopies(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<FileStoreStatus>().Started.TrySetResult();
    }

    private static FilesSettings ReadSettings(IConfigurationSection section, string directory, NodeId node)
    {
        var minFree = Bytes(section, "MinFreeBytes") ?? FilesSettings.DefaultMinFreeBytes;
        var quotas = section.GetSection("Quotas").GetChildren()
            .ToDictionary(c => c.Key, c => Bytes(section.GetSection("Quotas"), c.Key)!.Value, StringComparer.Ordinal);
        var accept = section["ScannerFailurePolicy"] switch
        {
            null or "" or "reject" => false,
            "accept" => true,
            _ => throw new InvalidOperationException($"{section.Path}:ScannerFailurePolicy must be reject or accept."),
        };
        TimeSpan? grace = null;
        if (section["UnreferencedGrace"] is { Length: > 0 } text)
        {
            grace = TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var parsed) && parsed >= TimeSpan.FromHours(1)
                ? parsed
                : throw new InvalidOperationException($"{section.Path}:UnreferencedGrace must be a time of an hour or more, e.g. 1.00:00:00.");
        }

        var rate = Bytes(section, "CopyBytesPerSecond") ?? FilesSettings.DefaultCopyBytesPerSecond;
        if (rate < 1024 * 1024)
        {
            throw new InvalidOperationException($"{section.Path}:CopyBytesPerSecond must be 1048576 (1 MB) or more.");
        }

        return new FilesSettings(directory, node, minFree, quotas, accept, grace, section["AdoptStore"],
            string.Equals(section["AllowLargeSweep"], "true", StringComparison.OrdinalIgnoreCase), rate);
    }

    private static IFileScanner Scanner(IConfigurationSection section)
    {
        switch (section["Scanner"])
        {
            case null or "" or "none":
                return new NoopScanner();
            case "clamd":
                var address = section["ScannerAddress"] is { Length: > 0 } a ? a : "localhost:3310";
                var colon = address.LastIndexOf(':');
                return colon > 0 && ushort.TryParse(address.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                    ? new ClamdScanner(address[..colon].Trim('[', ']'), port, TimeSpan.FromMinutes(2))
                    : throw new InvalidOperationException($"{section.Path}:ScannerAddress must be host:port.");
            default:
                throw new InvalidOperationException($"{section.Path}:Scanner must be none or clamd.");
        }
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
