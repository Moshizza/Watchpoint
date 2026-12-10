using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Internal.Protocol;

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
}
