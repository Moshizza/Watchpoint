using Watchpoint.Automations.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Scheduling;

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
        services.AddSingleton<IActiveCalendars, Calendars>();
        services.AddStartupTask<LoadTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
    }

    private sealed class Calendars(ICalendarService calendars) : IActiveCalendars
    {
        public bool IsActive(string calendar, DateTimeOffset at) => calendars.IsActive(calendar, at);
    }

    /// <summary>Phase <c>Configuration</c>: loads the published automations once the schema migrations have run.</summary>
    private sealed class LoadTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Automations: load the published ones";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Automations.AutomationsModule.LoadAsync(services, ct);
    }
}
