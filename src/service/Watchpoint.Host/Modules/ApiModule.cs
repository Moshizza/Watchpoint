using System.Reflection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Hosting;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>The REST framework and its system endpoints (spec API §4–§7). Last module: it validates every mapped endpoint.</summary>
public sealed class ApiModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Api";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        var node = context.Node;
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
        var info = new SystemInfo(node.Node.Id, node.Node.Name, node.Node.Environment.ToString().ToLowerInvariant(), version,
            [.. ModuleCatalog.All.Select(m => m.Name.ToLowerInvariant())], [.. node.Http.Urls], node.Http.EffectiveDesktopSignInPort());
        services.AddApiStorage();
        services.AddWatchpointApi(context.Configuration, info, isProduction: !context.IsDevelopment);
        services.AddSingleton<ISiteNameProvider, RegistrySiteName>();
        services.AddSingleton<ISiteAppearanceProvider, RegistrySiteAppearance>();

        // Effective rights changes re-filter live subscriptions (API §8.6); the system event of RGT §6 is still published when a sink exists.
        services.TryAddSingleton<IRightsChangedSink, LiveRightsChangedSink>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapWatchpointApi();

    private sealed class RegistrySiteName(IServiceProvider services) : ISiteNameProvider
    {
        public string? GetSiteName()
        {
            try
            {
                return services.GetService<IRegistryReader>()?.Site.Name.Default;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    private sealed class RegistrySiteAppearance(IServiceProvider services) : ISiteAppearanceProvider
    {
        public AppearanceInfo? GetAppearance()
        {
            try
            {
                return services.GetService<IRegistryReader>()?.Site.Appearance is { } look ? new AppearanceInfo(look.Skin, look.Colours) : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    private sealed class LiveRightsChangedSink(ILiveHubControl live, IServiceProvider services, TimeProvider time) : IRightsChangedSink
    {
        public void RightsChanged(IReadOnlyCollection<UserId> users)
        {
            foreach (var user in users)
            {
                live.RightsChanged(user);
            }

            if (services.GetService<ISystemEventSink>() is { } events)
            {
                var payload = new Dictionary<string, string?> { ["userIds"] = string.Join(',', users.Select(u => u.Value.ToString())) };
                _ = events.PublishAsync(new IdentitySystemEvent("rights.changed", IdentitySystemEventSeverity.Info, payload, time.GetUtcNow()), CancellationToken.None).AsTask();
            }
        }
    }
}
