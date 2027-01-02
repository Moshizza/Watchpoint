using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Time;
using Watchpoint.Scheduling.Internal;

namespace Watchpoint.Scheduling;

/// <summary>
/// The time triggers of work that one node does under a lease of its own (spec SCH §5). They fire on that node, where the work is, and not on the one that fires
/// those of the site: nothing has to be sent from one to the other. Everything else is as for those, the stored state included.
/// </summary>
public sealed class LeasedTimeTriggers : IAsyncDisposable
{
    private readonly TimeTriggerService _triggers;
    private readonly SchedulerRunner _runner;

    /// <summary>Creates them; nothing fires before <see cref="Start"/>.</summary>
    /// <param name="services">The services, with <see cref="SchedulingServiceCollectionExtensions.AddSchedulingStorage"/>.</param>
    /// <param name="lease">The lease of the work.</param>
    /// <param name="owner">Who registers the triggers.</param>
    public LeasedTimeTriggers(IServiceProvider services, string lease, ITriggerOwner owner)
    {
        ArgumentNullException.ThrowIfNull(services);
        var time = services.GetRequiredService<TimeProvider>();
        _triggers = new TimeTriggerService(time, services.GetRequiredService<ICalendarService>(), services.GetRequiredService<ITriggerStateStore>(),
            services.GetRequiredService<ILocationGeoProvider>(), services.GetRequiredService<ILogger<TimeTriggerService>>(), active: false);
        _runner = new SchedulerRunner(_triggers, services.GetRequiredService<ILeaseGate>(), () => [owner], time, services.GetRequiredService<ILogger<SchedulerRunner>>(), lease);
    }

    /// <summary>Gets where they are registered.</summary>
    public ITimeTriggerService Triggers => _triggers;

    /// <summary>Lets them fire whenever this node holds the lease. The schema and the owner must be ready.</summary>
    public void Start() => _runner.Start();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _runner.DisposeAsync().ConfigureAwait(false);
        _triggers.Dispose();
    }
}
