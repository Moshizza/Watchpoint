using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Alarms;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Hosting;
using Watchpoint.Scheduling;

namespace Watchpoint.Host.Modules;

/// <summary>Alarms module (spec ALM, HST §5.2): rules, evaluation, lifecycle, live topic and the alarm endpoints.</summary>
public sealed class AlarmsModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Alarms";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        services.TryAddSingleton<ICalendarProbe>(sp => sp.GetService<ICalendarService>() is { } calendars ? new SchedulingProbe(calendars) : NoCalendars.Instance);
        services.TryAddSingleton<IAlarmViewerDirectory>(sp => sp.GetService<Watchpoint.Rights.Contracts.IRightsEvaluator>() is { } rights
            ? new RightsViewerDirectory(rights, sp.GetService<Watchpoint.Rights.Contracts.IUserGroupService>(), sp.GetRequiredService<TimeProvider>())
            : new UnrestrictedViewers());
        services.AddWatchpointExpressions();
        services.AddWatchpointAlarms(notifyMaxAge: context.Configuration.GetValue<TimeSpan?>("Alarms:NotifyMaxAge"));
        services.AddWatchpointAlarmsStorage();
        services.AddStartupTask<AlarmsStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapAlarmEndpoints();

    /// <summary>Phase <c>Configuration</c>: loads the rules once the schema migrations have run.</summary>
    private sealed class AlarmsStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Alarms: load rules";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Alarms.AlarmsModule.LoadAsync(services, ct);
    }

    private sealed class SchedulingProbe : ICalendarProbe
    {
        private readonly ICalendarService _calendars;

        public SchedulingProbe(ICalendarService calendars)
        {
            _calendars = calendars;
            _calendars.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler? Changed;

        public bool IsActive(string calendar, DateTimeOffset at) => _calendars.IsActive(calendar, at);

        public bool Exists(string calendar) => _calendars.Get(calendar).IsSuccess;
    }

    /// <summary>The audience facts from RGT (ALM §13): the user's groups, the priority range and system scope of <c>alarms.view</c>.</summary>
    private sealed class RightsViewerDirectory(Watchpoint.Rights.Contracts.IRightsEvaluator rights, Watchpoint.Rights.Contracts.IUserGroupService? groups, TimeProvider time)
        : IAlarmViewerDirectory
    {
        private static readonly Watchpoint.Kernel.Ids.PermissionCode _view = Watchpoint.Kernel.Ids.PermissionCode.FromTrusted(AlarmPermissions.View);

        public AlarmViewer Viewer(Watchpoint.Kernel.Ids.UserId user)
        {
            var memberOf = groups?.List().Where(g => g.Members.Contains(user)).Select(g => g.Id).ToHashSet() ?? [];
            var system = rights.Authorize(user, _view, new Watchpoint.Rights.Contracts.AuthorizationTarget.System(), time.GetUtcNow());
            var range = system.EffectiveConstraints.Priorities;
            return new AlarmViewer(memberOf, range?.Min ?? 1, range?.Max ?? 1000, system.Allowed);
        }

        public string? GroupName(Watchpoint.Kernel.Ids.UserGroupId group, string language) =>
            groups is not null && groups.Get(group).TryGetValue(out var found, out _) ? found.Name.Resolve(language) : null;
    }

    private sealed class UnrestrictedViewers : IAlarmViewerDirectory
    {
        public AlarmViewer Viewer(Watchpoint.Kernel.Ids.UserId user) => AlarmViewer.Unrestricted;
    }

    private sealed class NoCalendars : ICalendarProbe
    {
        public static readonly NoCalendars Instance = new();

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public bool IsActive(string calendar, DateTimeOffset at) => false;

        public bool Exists(string calendar) => false;
    }
}
