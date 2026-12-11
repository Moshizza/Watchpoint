using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;

namespace Watchpoint.Api.Internal.Discovery;

/// <summary>Registration of the node advertiser (spec DSK §10).</summary>
internal static class DiscoveryRegistration
{
    /// <summary>
    /// Whether the node advertises itself: setting <c>Discovery:Enabled</c>; default true, false in containers
    /// (<c>DOTNET_RUNNING_IN_CONTAINER=true</c>), whose multicast rarely reaches the operators' network.
    /// </summary>
    /// <param name="configuration">The configuration.</param>
    /// <param name="inContainer">Whether the node runs in a container.</param>
    /// <returns>Whether to advertise.</returns>
    public static bool IsEnabled(IConfiguration configuration, bool inContainer) =>
        configuration.GetValue<bool?>("Discovery:Enabled") ?? !inContainer;

    /// <summary>Whether the process runs in a container (set by the official .NET images).</summary>
    /// <returns>Whether in a container.</returns>
    public static bool InContainer() =>
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Adds the advertiser when enabled.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddSiteDiscovery(this IServiceCollection services, IConfiguration configuration)
    {
        if (IsEnabled(configuration, InContainer()))
        {
            services.AddHostedService(sp => new DnsSdAdvertiser(
                () => new UdpMulticastSocket(),
                UdpMulticastSocket.UnicastAddresses,
                sp.GetRequiredService<IServer>(),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp.GetRequiredService<SystemInfo>(),
                sp.GetService<ISiteNameProvider>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<DnsSdAdvertiser>>()));
        }

        return services;
    }
}
