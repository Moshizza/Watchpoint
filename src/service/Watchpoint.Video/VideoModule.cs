using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Proxy;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video;

/// <summary>Registers video (spec VID).</summary>
public static class VideoModule
{
    /// <summary>Adds the media gateway and the streams. Registry, rights, sessions, connections, audit and the supervisor come from their modules.</summary>
    /// <param name="services">The services.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="node">The name of the node.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddWatchpointVideo(this IServiceCollection services, VideoSettings settings, string node)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(settings);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(settings);
        services.AddSingleton<VideoMetrics>();
        services.AddSingleton<GatewayFiles>();
        services.AddSingleton<IGatewayProcess, GatewayProcess>();
        services.AddSingleton<IGatewayClient, GatewayClient>();
        services.AddSingleton<GatewayMonitor>();
        services.AddSingleton<VideoRights>();
        services.AddSingleton<ICameras, Cameras>();
        services.AddSingleton<Tickets>();
        services.AddSingleton<StreamBroker>();
        services.AddSingleton<Viewers>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<VideoService>(sp, node));
        services.AddSingleton<IVideoService>(sp => sp.GetRequiredService<VideoService>());
        services.AddSingleton<IVideoGateways>(sp => sp.GetRequiredService<VideoService>());
        return services;
    }

    /// <summary>Starts the media gateway, once the node has cleaned up the programs an earlier one left. Does not wait for it.</summary>
    /// <param name="services">The service provider.</param>
    public static void Start(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<Viewers>();
        services.GetRequiredService<StreamBroker>().Start();
        services.GetRequiredService<GatewayMonitor>().Start();
    }

    /// <summary>Stops watching the gateway; the supervisor stops it after that.</summary>
    /// <param name="services">The service provider.</param>
    /// <returns>A task that ends when nothing runs any more.</returns>
    public static async Task StopAsync(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        await services.GetRequiredService<StreamBroker>().DisposeAsync().ConfigureAwait(false);
        await services.GetRequiredService<GatewayMonitor>().DisposeAsync().ConfigureAwait(false);
    }
}
