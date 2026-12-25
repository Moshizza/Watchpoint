using Watchpoint.Hosting;

namespace Watchpoint.Host.Modules;

/// <summary>Automations module (spec AUT, HST §5.2): flow documents, their checks and their publishing. They do not run yet.</summary>
public sealed class AutomationsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Automations";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        Watchpoint.Automations.AutomationsModule.AddWatchpointAutomations(services);
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
    }
}
