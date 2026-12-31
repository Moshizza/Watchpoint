using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Kernel.Time;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Scheduling.Internal;
using Watchpoint.Scheduling.Internal.Configuration;
using Watchpoint.Scheduling.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scheduling;

/// <summary>
/// DbContext-backed trigger state store for persisting in table <c>wp_scheduling.trigger_state</c>.
/// </summary>
public sealed class DbTriggerStateStore : ITriggerStateStore
{
    private readonly IDbContextFactory<SchedulingDbContext> _factory;

    /// <summary>Creates a DbTriggerStateStore.</summary>
    public DbTriggerStateStore(IDbContextFactory<SchedulingDbContext> factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async ValueTask<TriggerState?> GetAsync(string owner, string key, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entity = await db.TriggerStates.FindAsync([owner, key], ct).ConfigureAwait(false);
        return entity is null ? null : StateOf(entity);
    }

    /// <inheritdoc/>
    public async ValueTask SetAsync(string owner, string key, TriggerState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entity = await db.TriggerStates.AsTracking().FirstOrDefaultAsync(t => t.Owner == owner && t.Key == key, ct).ConfigureAwait(false);
        if (entity is null)
        {
            entity = new TriggerStateEntity { Owner = owner, Key = key };
            db.TriggerStates.Add(entity);
        }

        var next = state.After(StateOf(entity));
        entity.LastFiredAt = next.HandledUpTo;
        entity.FiredJson = new FiredTimes(next.Fired).ToJson();
        entity.Definition = next.Definition;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static TriggerState StateOf(TriggerStateEntity entity) => new(entity.LastFiredAt, FiredTimes.Parse(entity.FiredJson).Ranges, entity.Definition);
}

/// <summary>
/// Service collection extension methods for scheduling module (spec SCH §2).
/// </summary>
public static class SchedulingServiceCollectionExtensions
{
    /// <summary>Registers scheduling services, state store, and evaluation components.</summary>
    public static IServiceCollection AddScheduling(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<CalendarService>();
        services.AddSingleton<ICalendarService>(sp => sp.GetRequiredService<CalendarService>());
        services.AddSingleton(sp => new CalendarUses(sp.GetRequiredService<CalendarService>(), sp.GetServices<ICalendarReferenceProvider>, sp.GetRequiredService<ILogger<CalendarUses>>()));
        services.AddSingleton<ICalendarUsage>(sp => sp.GetRequiredService<CalendarUses>());
        services.AddSingleton<ICalendarFaults>(sp => sp.GetRequiredService<CalendarUses>());
        services.AddSingleton<ITriggerStateStore, InMemoryTriggerStateStore>();
        services.AddSingleton<ILocationGeoProvider, DefaultLocationGeoProvider>();
        services.AddSingleton<ITriggerDispatcher, PoolTriggerDispatcher>();
        services.AddSingleton<ITimeTriggerService, TimeTriggerService>();

        return services;
    }

    /// <summary>
    /// Stores calendars and holiday sets in <c>wp_scheduling</c> (spec SCH §6) and makes them publishable by the configuration module
    /// (<c>scheduling.calendar</c>, <c>scheduling.holidaySet</c>, spec CFG §4). Call after <see cref="AddScheduling"/>; the host calls
    /// <see cref="LoadSchedulingAsync"/> once the schema is migrated. Without it, calendars live in memory and cannot be published.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddSchedulingStorage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<SchedulingDbContext>(SchedulingDbContext.ModuleName, p => p.Add<SchedulingPostgresDbContext>("postgres"));
        services.AddSingleton<ICalendarStore, EfCalendarStore>();
        services.AddSingleton<SchedulingConfigDocuments>();
        services.AddSingleton<IConfigModuleDocuments>(sp => sp.GetRequiredService<SchedulingConfigDocuments>());
        services.AddSingleton<IConfigApplier, SchedulingConfigApplier>();
        services.AddConfigurationPart(ConfigurationParts.Scheduling, (sp, ct) => sp.LoadSchedulingAsync(ct));

        // Last fire times survive a restart, and one node of a cluster fires (StartTimeTriggers).
        services.Replace(ServiceDescriptor.Singleton<ITriggerStateStore, DbTriggerStateStore>());
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>();
        services.AddSingleton(sp => new TimeTriggerService(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ICalendarService>(),
            sp.GetRequiredService<ITriggerStateStore>(), sp.GetRequiredService<ILocationGeoProvider>(), sp.GetRequiredService<ILogger<TimeTriggerService>>(),
            sp.GetRequiredService<ITriggerDispatcher>(), active: false));
        services.Replace(ServiceDescriptor.Singleton<ITimeTriggerService>(sp => sp.GetRequiredService<TimeTriggerService>()));
        services.AddSingleton<IOutsideWork, TriggersOutsideWork>();
        services.AddSingleton(sp => new SchedulerRunner(sp.GetRequiredService<TimeTriggerService>(), sp.GetRequiredService<ILeaseGate>(),
            sp.GetServices<ITriggerOwner>, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<SchedulerRunner>>()));
        return services;
    }

    /// <summary>
    /// Starts firing time triggers on the node that holds the lease <c>scheduler</c> (spec SCH §5): the host calls it once the modules that
    /// own triggers are ready. Only with <see cref="AddSchedulingStorage"/>; without it triggers fire from their registration on.
    /// </summary>
    /// <param name="services">The service provider.</param>
    public static void StartTimeTriggers(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<SchedulerRunner>().Start();
    }

    /// <summary>Loads the stored calendars and holiday sets.</summary>
    /// <param name="services">The service provider.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task LoadSchedulingAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        var (calendars, sets) = await services.GetRequiredService<ICalendarStore>().LoadAsync(cancellationToken).ConfigureAwait(false);
        services.GetRequiredService<CalendarService>().Load(calendars, sets);
    }
}
