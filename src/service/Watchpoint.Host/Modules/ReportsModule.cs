using Watchpoint.Hosting;
using Watchpoint.Reports;

namespace Watchpoint.Host.Modules;

/// <summary>Reports module (spec RPT, HST §5.2): templates, data sources, execution and rendering.</summary>
public sealed class ReportsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Reports";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddWatchpointReports();
        services.AddStartupTask<ReportsStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapReportsEndpoints();

    /// <summary>Phase <c>Configuration</c>: registers the object type, loads the templates after the migrations.</summary>
    private sealed class ReportsStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Reports: register the object type and load the templates";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Reports.ReportsModule.LoadAsync(services, ct);
    }
}
