using System.Reflection;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Scheduling.Contracts;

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
        services.AddSingleton<IIntegrationHealthSource>(sp => new IntegrationSource(sp.GetService<IConnectionManager>(), sp.GetService<IHostRegistry>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ICalendarHealthSource>(sp => new CalendarSource(sp.GetService<ICalendarFaults>()));
        services.AddSingleton<ILicenceHealthSource>(sp => new LicenceSource(sp.GetRequiredService<ILicenceGate>()));
        Watchpoint.Health.HealthModule.AddWatchpointHealth(services, Path.Combine(context.Paths.Data, "diagnostics"),
            [.. new[] { context.Paths.Data, context.Paths.Logs }.Distinct(StringComparer.Ordinal)]);
        services.AddStartupTask<HealthStartupTask>();
        services.AddStartupTask<HealthStartTask>();
    }

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints) => Watchpoint.Health.HealthEndpoints.MapHealthEndpoints(endpoints);

    internal static string Camel(string role) => role.Length == 0 ? role : char.ToLowerInvariant(role[0]) + role[1..];

    /// <summary>Phase <c>Configuration</c>: loads the health thresholds once the schema migrations have run.</summary>
    private sealed class HealthStartupTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Configuration;

        public string Name => "Health: load thresholds";

        public Task ExecuteAsync(CancellationToken ct) => Watchpoint.Health.HealthModule.LoadAsync(services, ct);
    }

    /// <summary>End of phase <c>Edge</c>: starts the health loops, after the licence's first validation in the same phase.</summary>
    private sealed class HealthStartTask(IServiceProvider services) : IStartupTask
    {
        public StartupPhase Phase => StartupPhase.Edge;

        public int Order => 100;

        public string Name => "Health: start the loops";

        public Task ExecuteAsync(CancellationToken ct)
        {
            Watchpoint.Health.HealthModule.Start(services);
            return Task.CompletedTask;
        }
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

    /// <summary>The licence state and quota usage (spec LIC) as the licence collector reads them.</summary>
    internal sealed class LicenceSource(ILicenceGate gate) : ILicenceHealthSource
    {
        public LicenceSample Sample()
        {
            var status = gate.Status;
            var state = status.State switch
            {
                LicenceState.Grace => LicenceHealthState.Grace,
                LicenceState.Restricted or LicenceState.Unlicensed => LicenceHealthState.Restricted,
                _ => LicenceHealthState.Valid,
            };
            var graceUntil = status.Issues.Select(i => i.GraceUntil).OfType<DateTimeOffset>().DefaultIfEmpty().Min();
            var quotas = Enum.GetValues<QuotaName>()
                .Select(q => gate.CheckQuota(q, 0))
                .Where(c => c.Limit is > 0)
                .Select(c => new QuotaUsageSample(Camel(c.Quota.ToString()), (long)Math.Ceiling(c.Used), (long)c.Limit!.Value))
                .ToList();
            return new LicenceSample(state, graceUntil == default ? null : graceUntil, quotas);
        }
    }

    /// <summary>The objects whose calendar does not exist (spec SCH §8) as the configuration collector reads them.</summary>
    internal sealed class CalendarSource(ICalendarFaults? faults) : ICalendarHealthSource
    {
        public async ValueTask<CalendarFaultsSample> SampleAsync(CancellationToken ct)
        {
            var found = faults is null ? [] : await faults.FindAsync(ct).ConfigureAwait(false);
            int Count(string module) => found.Where(f => f.Kind.StartsWith(module, StringComparison.Ordinal)).DistinctBy(f => (f.Kind, f.Id)).Count();
            return new CalendarFaultsSample([.. found.Select(f => f.Calendar).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                Count("alarms."), Count("rights."));
        }
    }

    /// <summary>The connections and integration hosts (spec IRT, IHO) as the integrations collector reads them.</summary>
    internal sealed class IntegrationSource(IConnectionManager? connections, IHostRegistry? hosts, TimeProvider time) : IIntegrationHealthSource
    {
        public IReadOnlyList<ConnectionSample> Connections() => connections is null ? [] :
        [
            .. connections.List().Select(c => (Connection: c, Status: connections.GetStatus(c.Id)))
                .Where(x => x.Status.State is not (ConnectionState.Configured or ConnectionState.Disabled))
                .Select(x => new ConnectionSample(x.Connection.Id.Value, x.Connection.Name.Default, Map(x.Status.State), x.Status.Since, x.Status.Reason?.Key, false, false)),
        ];

        public IReadOnlyList<HostSample> Hosts() => hosts is null ? [] :
        [
            .. hosts.All.Where(h => h.Enabled)
                .Select(h => new HostSample(h.Id.Value, h.Name.Default, Map(h.State), h.UnavailableSince ?? h.LastSeen ?? time.GetUtcNow(), h.Restarts, h.Kind == HostKind.Remote)),
        ];

        internal static IntegrationState Map(ConnectionState state) => state switch
        {
            ConnectionState.Connected => IntegrationState.Connected,
            ConnectionState.Degraded => IntegrationState.Degraded,
            ConnectionState.Starting or ConnectionState.Reconnecting => IntegrationState.Reconnecting,
            ConnectionState.Faulted => IntegrationState.Faulted,
            _ => IntegrationState.Stopped,
        };

        internal static IntegrationState Map(HostState state) => state switch
        {
            HostState.Ready => IntegrationState.Connected,
            HostState.Starting or HostState.Backoff => IntegrationState.Reconnecting,
            HostState.Faulted or HostState.Unavailable => IntegrationState.Faulted,
            _ => IntegrationState.Stopped,
        };
    }
}
