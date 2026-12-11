using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.Hosting.Internal.Remote;

namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>Registration of isolated integration hosts.</summary>
public static class HostingServiceCollectionExtensions
{
    /// <summary>Adds isolated hosts: <see cref="IIsolatedHosts"/> and the host link server (a hosted service).</summary>
    /// <param name="services">The services.</param>
    /// <param name="options">The <c>Hosts:*</c> settings.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointIsolatedHosts(this IServiceCollection services, HostingOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        services.AddSingleton(HostLinkEndpoint.Default(options));
        services.AddSingleton<IHostLauncher>(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Watchpoint.Integrations.Hosting");
            return new ProcessHostLauncher(options, ResourceLimiters.Select(ResourceLimiters.ForPlatform(options), logger), logger);
        });
        services.AddSingleton(sp => new IsolatedHostManager(options, sp.GetRequiredService<IHostLauncher>(), sp.GetRequiredService<HostLinkEndpoint>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<ILoggerFactory>(), sp.GetServices<IHostObserver>()));
        services.AddSingleton<IIsolatedHosts>(sp => sp.GetRequiredService<IsolatedHostManager>());
        services.AddSingleton<IIsolatedHostDirectory>(sp => sp.GetRequiredService<IsolatedHostManager>());
        services.AddSingleton<IHostedService>(sp => ActivatorUtilities.CreateInstance<HostLinkServer>(sp));
        return services;
    }

    /// <summary>
    /// Adds remote hosts (IHO §8–§10): <see cref="IRemoteHosts"/> and the mTLS host link listener on
    /// <see cref="HostingOptions.RemoteUrls"/> (<see cref="IRemoteHostListener"/>, started by the node). Needs an
    /// <see cref="IRemoteHostTrust"/> (the host registry).
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="options">The <c>Hosts:*</c> settings.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddWatchpointRemoteHosts(this IServiceCollection services, HostingOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddSingleton(options);
        services.AddSingleton(sp => new RemoteHostManager(options, sp.GetRequiredService<IRemoteHostTrust>(), sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILoggerFactory>(), sp.GetServices<IHostObserver>()));
        services.AddSingleton<IRemoteHosts>(sp => sp.GetRequiredService<RemoteHostManager>());
        services.AddSingleton<IRemoteHostListener>(sp => new RemoteLinkServer(sp.GetRequiredService<RemoteHostManager>(), options,
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<ILoggerFactory>()));
        return services;
    }
}
