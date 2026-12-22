using System.Reflection;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Hosting;

namespace Watchpoint.Host.Modules;

/// <summary>Health module (spec HLT): system health dashboard, thresholds, capacity advisor, diagnostic bundles.</summary>
public sealed class HealthModule : IWatchpointModule
{
    /// <inheritdoc />
    public string Name => "Health";

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);
        var node = context.Node;
        var self = new HealthNode(node.Node.Id, node.Node.Name, [.. node.Node.Roles.Select(Camel)]);
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
        services.AddSingleton<IHealthEnvironment>(sp => new HostHealthEnvironment(self, node.Site.Id, version, sp.GetService<IClusterMembership>()));
        services.AddSingleton<INodeLoadSource>(sp => new ClusterLoadSource(sp.GetService<IClusterMembership>()));
        Watchpoint.Health.HealthModule.AddWatchpointHealth(services, Path.Combine(context.Paths.Data, "diagnostics"),
            [.. new[] { context.Paths.Data, context.Paths.Logs }.Distinct(StringComparer.Ordinal)]);
        services.AddStartupTask<HealthStartupTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => Watchpoint.Health.HealthEndpoints.MapHealthEndpoints(endpoints);

    internal static string Camel(string role) => role.Length == 0 ? role : char.ToLowerInvariant(role[0]) + role[1..];

    /// <summary>Phase <c>Configuration</c>: registers the health system events and loads the thresholds once the schema migrations have run.</summary>
    private sealed class HealthStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Health: register events and load thresholds";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Health.HealthModule.LoadAsync(services, ct);
    }

    /// <summary>This node and the cluster members (only this node without <c>Cluster:Enabled</c>).</summary>
    private sealed class HostHealthEnvironment(HealthNode self, Guid siteId, string version, IClusterMembership? membership) : IHealthEnvironment
    {
        public HealthNode Self => self;

        public IReadOnlyList<HealthNode> Members => membership is null
            ? [self]
            : [.. membership.Members.Where(m => m.State != NodeState.Left)
                .Select(m => new HealthNode(m.Id.Value, m.Name, [.. m.Roles.Select(r => Camel(r.ToString()))]))];

        public Guid SiteId => siteId;

        public string Version => version;
    }

    /// <summary>The devices, connections and partitions this node owns (cluster heartbeat load).</summary>
    private sealed class ClusterLoadSource(IClusterMembership? membership) : INodeLoadSource
    {
        public NodeLoadSample Sample()
        {
            var load = membership?.Members.FirstOrDefault(m => m.Id == membership.Self)?.Load ?? NodeLoad.Empty;
            return new NodeLoadSample(load.Devices, load.Connections, load.Partitions, 0);
        }
    }
}
