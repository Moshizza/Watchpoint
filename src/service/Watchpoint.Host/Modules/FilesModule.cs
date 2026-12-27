using Watchpoint.Hosting;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Host.Modules;

/// <summary>File store module (spec FIL): blobs in <c>Paths:Files</c>, metadata in <c>wp_files</c>.</summary>
public sealed class FilesModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Files";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        Watchpoint.Files.FilesModule.AddWatchpointFiles(services, context.Configuration, context.Paths.Files, NodeId.From(context.Node.Node.Id));
        services.AddStartupTask<FilesStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => Watchpoint.Files.FilesEndpoints.MapFilesEndpoints(endpoints);

    /// <summary>Phase <c>Configuration</c>: removes what a crash left of uploads, before anything can upload.</summary>
    private sealed class FilesStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Files: remove unfinished uploads";

        public async Task ExecuteAsync(CancellationToken ct)
        {
            Watchpoint.Files.FilesModule.CleanUnfinished(services);
            await Watchpoint.Files.FilesModule.CheckStoreAsync(services, ct).ConfigureAwait(false);
            await Watchpoint.Files.FilesModule.ReopenUploadsAsync(services, ct).ConfigureAwait(false);
            Watchpoint.Files.FilesModule.StartCopies(services);
        }
    }
}
