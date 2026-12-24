using Watchpoint.Events;
using Watchpoint.Events.Contracts;
using Watchpoint.Hosting;

namespace Watchpoint.Host.Modules;

/// <summary>
/// Events module (spec EVT, HST §5.2): the system event catalogue and publisher, derived health events, operator notes, the
/// journal over history, the live <c>events</c> feed and the journal export, with their endpoints.
/// </summary>
public sealed class EventsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Events";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        services.AddWatchpointEvents(Path.Combine(context.Paths.Data, "exports"));
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapEventsEndpoints().MapPrivacyEndpoints();
}
