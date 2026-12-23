using Watchpoint.Hosting;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>Model module (spec MOD §3, HST §5.2): the type catalogue the integration runtime registers package types with.</summary>
public sealed class ModelModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Model";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddWatchpointModel();
        services.AddStartupTask<ModelStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapModelEndpoints();

    /// <summary>Phase <c>Catalogue</c>, order 0: loads the stored package types before the packages are scanned (MOD §5.1).</summary>
    private sealed class ModelStartupTask(IServiceProvider services, IStorageStartup storage) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Catalogue;

        public int Order => 0;

        public string Name => "Model: load stored types";

        public Task ExecuteAsync(CancellationToken ct) =>
            StorageStartupExitCode.RunAsync(() => storage.LoadAsync(token => Watchpoint.Model.ModelModule.LoadAsync(services, token), ct));
    }
}
