using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Host;

namespace Watchpoint.Scripting;

/// <summary>Registration of scripting (SCR): the script host process, its link and <see cref="IScriptHost"/>.</summary>
public static class ScriptingModule
{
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
                sp.GetRequiredService<ScriptingMetrics>());
        });
        services.AddSingleton<IScriptHost>(sp => sp.GetRequiredService<ScriptHostManager>());
        services.AddHostedService(sp => new ScriptHostServer(sp.GetRequiredService<ScriptHostManager>(), sp.GetRequiredService<ILoggerFactory>()));
        return services;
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
        services.AddSingleton<IScriptApiArea, TimeArea>();
        services.AddSingleton<IScriptApiDispatcher>(sp => ActivatorUtilities.CreateInstance<ScriptApiGateway>(sp, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Watchpoint.Scripting")));
        return services;
    }
}
