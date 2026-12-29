using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Api.Internal.Live.Topics;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Api.Contracts.Live;

/// <summary>Registration of the live hub and its topics (spec API §8).</summary>
public static class LiveServiceCollectionExtensions
{
    /// <summary>Registers a live topic; the module that owns the data calls it (spec API §8.5).</summary>
    /// <typeparam name="T">The topic type.</typeparam>
    /// <param name="services">The services.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddLiveTopic<T>(this IServiceCollection services)
        where T : class, ILiveTopic
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ILiveTopic, T>();
        return services;
    }

    internal static IServiceCollection AddLiveHub(this IServiceCollection services, IConfiguration configuration, bool isProduction)
    {
        var options = new LiveOptions { AllowJsonProtocol = !isProduction };
        configuration.GetSection("Live").Bind(options);
        services.AddSingleton(options);
        services.AddSingleton(Options.Create(options));
        services.AddSingleton<LiveMetrics>();
        services.AddSingleton<LiveConnections>();
        services.AddSingleton<ILiveHubControl>(sp => sp.GetRequiredService<LiveConnections>());
        services.AddSingleton<LiveSystemState>();
        services.AddSingleton<ILiveSystemPublisher>(sp => sp.GetRequiredService<LiveSystemState>());
        services.AddLiveTopic<SystemTopic>();
        services.AddLiveTopic<JobsTopic>();
        services.AddLiveTopic<PopupsTopic>();
        services.AddHostedService<LiveShutdownService>();
        services.TryAddSingleton<ISessionEventSink, LiveSessionEventSink>();
        services.AddSignalR(o =>
        {
            o.KeepAliveInterval = TimeSpan.FromSeconds(15);
            o.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
            o.SupportedProtocols = options.AllowJsonProtocol ? ["messagepack", "json"] : ["messagepack"];
            o.AddFilter<LiveRefusalFilter>();
        }).AddMessagePackProtocol();
        services.AddSingleton<LiveRefusalFilter>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<HubConnectionHandler<LiveHub>>(
            sp, new LiveRefusalLoggerFactory(sp.GetRequiredService<ILoggerFactory>())));
        return services;
    }

    internal static IEndpointRouteBuilder MapLiveHub(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHub<LiveHub>(LiveHub.Path);
        return endpoints;
    }
}

/// <summary>Sends <c>Closing("shutdown")</c> to every connection when the host stops (spec API §8.6).</summary>
internal sealed class LiveShutdownService(LiveConnections connections) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        connections.CloseAll("shutdown");
        // The send loops deliver Closing and abort their connections; give them a moment before the server stops.
        for (var i = 0; i < 20 && connections.Count > 0 && !cancellationToken.IsCancellationRequested; i++)
        {
            await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
        }
    }
}

/// <summary>Closes the live connections of a revoked session at once (the connection also polls, so a missed event costs at most a second).</summary>
internal sealed class LiveSessionEventSink(ILiveHubControl control) : ISessionEventSink
{
    public ValueTask PublishSessionRevokedAsync(SessionId sessionId, UserId userId, string reason, CancellationToken ct)
    {
        control.SessionClosed(sessionId, LiveClosings.Of(reason));
        return ValueTask.CompletedTask;
    }
}
