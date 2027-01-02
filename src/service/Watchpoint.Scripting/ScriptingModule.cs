using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Kernel.Time;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Hooks;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Scripting.Internal.Triggers;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scripting;

/// <summary>Registration of scripting (SCR): the script host process, its link and <see cref="IScriptHost"/>.</summary>
public static class ScriptingModule
{
    /// <summary>The lease of the node that runs the scripts of the site (SCR §6).</summary>
    public const string Lease = ScriptRunner.Lease;

    /// <summary>
    /// Registers <see cref="IScriptHost"/> and the script host link server. Optional: <see cref="IScriptApiDispatcher"/> (T8.04),
    /// <see cref="IScriptingLicence"/> (LIC; without it deployment is refused), <see cref="IScriptObserver"/>s.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="options">The settings.</param>
    /// <param name="hosting">The hosting options (resource limiter, cgroup root).</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddWatchpointScripting(this IServiceCollection services, ScriptingOptions? options = null, HostingOptions? hosting = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        options ??= new ScriptingOptions();
        hosting ??= new HostingOptions();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new ScriptingMetrics(sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));
        services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Watchpoint.Scripting");
            return new ScriptHostManager(
                options,
                HostProcessLaunchers.ForMachine(hosting, logger),
                ScriptHostServer.DefaultEndpoint(options.Endpoint),
                sp.GetService<IScriptApiDispatcher>(),
                sp.GetService<IScriptingLicence>(),
                sp.GetServices<IScriptObserver>(),
                sp.GetRequiredService<TimeProvider>(),
                logger,
                sp.GetRequiredService<ScriptingMetrics>(),
                sp.GetService<TriggerTable>());
        });
        services.AddSingleton<IScriptHost>(sp => sp.GetRequiredService<ScriptHostManager>());
        services.AddHostedService(sp => new ScriptHostServer(sp.GetRequiredService<ScriptHostManager>(), sp.GetRequiredService<ILoggerFactory>()));
        return services;
    }

    /// <summary>
    /// Registers the scripts as documents of the configuration, and the service that runs the published ones on one node of the site (SCR §6). Needs
    /// <see cref="AddWatchpointScripting"/>, configuration, storage, identity and rights.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddScriptObjects(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddModuleStorage<ScriptingDbContext>(ScriptingDbContext.ModuleName, p => p.Add<ScriptingPostgresDbContext>("postgres"));
        services.AddSingleton<IScriptStore, ScriptStore>();
        services.AddSingleton<IScriptStorage, ScriptStorage>();
        services.AddSingleton<EndpointSecrets>();
        services.AddSingleton<IConfigModuleDocuments, ScriptDocuments>();
        services.AddSingleton<IConfigApplier, ScriptApplier>();
        services.TryAddSingleton<ILeaseGate, AlwaysHeldLeaseGate>();
        services.AddSingleton<IRegistryConnectionCheck, StoredScriptCheck>();
        services.AddSingleton<DeviceCare>();
        services.AddSingleton<IHookCalls, HookCalls>();
        services.AddSingleton<HookSecrets>();
        services.AddSingleton<HookRuns>();
        services.AddSingleton<ScriptHooks>();
        services.AddSingleton<ScriptRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<ScriptRunner>());
        services.AddSingleton<IOutsideWork>(sp => sp.GetRequiredService<ScriptRunner>());
        services.AddSingleton<ScriptEventTypes>();
        services.AddSingleton<IDraftEventKinds>(sp => sp.GetRequiredService<ScriptEventTypes>());
        services.AddConfigurationPart(ConfigurationParts.Scripts, async (sp, ct) =>
        {
            sp.GetRequiredService<ScriptRunner>().Changed();
            await sp.GetRequiredService<ScriptEventTypes>().LoadAsync(ct).ConfigureAwait(false);
        });
        return services;
    }

    /// <summary>Reads the events that the published scripts declare. The host calls it on every node before the alarm rules are loaded, which name them.</summary>
    /// <param name="services">The service provider.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static Task LoadEventTypesAsync(IServiceProvider services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<ScriptEventTypes>().LoadAsync(ct);
    }

    /// <summary>Lets the scripts begin; the host calls it when the partitions run.</summary>
    /// <param name="services">The service provider.</param>
    public static void Start(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<ScriptRunner>().Begin();
    }

    /// <summary>Registers the times of the scripts that run on this node with <see cref="IScriptTimes"/>. The host calls it before they begin, and now and then: the time zone of the site can change.</summary>
    /// <param name="services">The service provider.</param>
    public static void RegisterTimes(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<ScheduleTriggers>().Register();
    }

    /// <summary>
    /// Registers the gateway that answers the API calls of scripts (SCR §7): <see cref="IScriptApiDispatcher"/>. It needs the modules whose things scripts reach.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddScriptApi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ScriptSchemas>();
        services.AddSingleton<ScriptErrorTexts>();
        services.AddSingleton<CallRates>();
        services.AddSingleton<SiteNames>();
        services.AddSingleton<Selectors>();
        services.AddSingleton<IScriptApiArea, DevicesArea>();
        services.AddSingleton<IScriptApiArea, CommandsArea>();
        services.AddSingleton<IScriptApiArea, AlarmsArea>();
        services.AddSingleton<IScriptApiArea, EventsArea>();
        services.AddSingleton<IScriptApiArea>(sp => ActivatorUtilities.CreateInstance<MessagesArea>(sp, new Lazy<TriggerCalls>(sp.GetRequiredService<TriggerCalls>)));
        services.AddSingleton<IScriptApiArea, NotifyArea>();
        services.AddSingleton<IScriptApiArea, AutomationsArea>();
        services.AddSingleton<IScriptApiArea, VirtualArea>();
        services.AddSingleton<IScriptApiArea, TimeArea>();
        services.AddSingleton<IScriptApiArea, StorageArea>();
        services.AddSingleton<IScriptApiArea, HttpArea>();
        services.AddSingleton<TriggerTable>();
        services.AddSingleton<TriggerCalls>();
        services.AddSingleton<TriggerMatcher>();
        services.TryAddSingleton<SiteZone>();
        services.AddSingleton<ScheduleTriggers>();
        services.AddHostedService<TriggerFollower>();
        services.AddSingleton<IScriptApiDispatcher>(sp => ActivatorUtilities.CreateInstance<ScriptApiGateway>(sp, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Watchpoint.Scripting")));
        return services;
    }
}
