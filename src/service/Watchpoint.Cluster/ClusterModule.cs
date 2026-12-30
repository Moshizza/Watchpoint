using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal;
using Watchpoint.Cluster.Internal.Failover;
using Watchpoint.Cluster.Internal.Files;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Cluster;

/// <summary>Registration of the cluster module (spec CLU §3).</summary>
public static class ClusterModule
{
    /// <summary>The name of the readiness health check (degraded while isolated).</summary>
    public const string HealthCheckName = "cluster";

    /// <summary>The reason not to join of a node that starts and has not loaded its registry yet: it waits, which is no error (CLU-U-116).</summary>
    public const string RegistryNotLoaded = "registry";

    /// <summary>
    /// Adds the cluster when <c>Cluster:Enabled</c> is set: membership (<c>wp_members</c>), the quorum monitor, the lease manager
    /// (<c>wp_leases</c>), join tokens (<c>wp_join_tokens</c>) and the ownership of partitions, connections and singletons, which
    /// replaces the single-node <see cref="IWorkOwnership"/> and <see cref="ILeaseGate"/> of the pipeline, and makes the API
    /// read-only while the node is isolated (<see cref="IApiWriteGate"/>). The host runs
    /// <see cref="IClusterLifecycle"/> after the event log streams exist and stops it after the workers drained; the cluster uses
    /// the event log servers on a connection of its own (<see cref="IEventLogConnectionOptions"/>). Without <c>Cluster:Enabled</c> nothing is added: the node
    /// owns everything (M1).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration root.</param>
    /// <param name="node">The node.</param>
    /// <param name="joinBlocked">
    /// Tells why the node must not join (e.g. <c>siteId</c> while the registry's site differs from <c>Site:Id</c>, CLU-U-081),
    /// or <see langword="null"/>.
    /// </param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException">A <c>Cluster</c> setting is out of range.</exception>
    public static IServiceCollection AddWatchpointCluster(
        this IServiceCollection services, IConfiguration configuration, ClusterNodeOptions node, Func<IServiceProvider, string?>? joinBlocked = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(node);
        var settings = ClusterSettings.Bind(configuration);
        services.AddSingleton(settings);
        if (!settings.Enabled)
        {
            return services;
        }

        services.AddLogging();
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(ClusterBuckets.For(settings));
        services.AddSingleton(new ClusterNodeIdentity(
            node.Id, node.Name, node.Roles, node.Version, node.Endpoints, Environment.OSVersion.Platform.ToString().ToLowerInvariant(), node.SiteId)
        {
            Runtime = CurrentRuntime(),
        });
        services.AddSingleton(sp => new QuorumMonitor(settings, Time(sp), Logger<QuorumMonitor>(sp)));
        services.AddSingleton(sp =>
        {
            var leases = new JetStreamLeaseManager(sp.GetRequiredService<ClusterBuckets>().Leases, node.Id, settings, Time(sp), Logger<JetStreamLeaseManager>(sp));
            var quorum = sp.GetRequiredService<QuorumMonitor>();
            leases.WriteSucceeded += quorum.ReportSuccess;
            leases.WriteFailed += quorum.ReportFailure;

            // A lease that is released to move is taken at once, not at the next interval.
            leases.Released += key =>
            {
                if (sp.GetRequiredService<PlacementMoves>().Pending(key, null) is not null)
                {
                    sp.GetRequiredService<OwnershipService>().Wake();
                }
            };
            return leases;
        });
        services.AddSingleton<ILeaseManager>(sp => sp.GetRequiredService<JetStreamLeaseManager>());
        services.AddSingleton(sp => new LeaseRenewer(sp.GetRequiredService<ILeaseManager>(), settings, Time(sp), Logger<LeaseRenewer>(sp)));
        services.AddSingleton(sp =>
        {
            var source = sp.GetService<IPlacementSource>();
            var load = new LoadReporter(sp.GetRequiredService<LeaseRenewer>(), source, sp.GetService<IPipelineStatistics>, Time(sp));
            var blocked = joinBlocked is null ? null : (Func<string?>)(() => joinBlocked(sp));
            return new MembershipService(
                sp.GetRequiredService<ClusterBuckets>().Members, sp.GetRequiredService<ClusterNodeIdentity>(), settings, sp.GetRequiredService<QuorumMonitor>(),
                Time(sp), Logger<MembershipService>(sp), blocked, load.Read, source is null ? null : () => source.LinkedHosts,
                // Asked at each heartbeat: the licence knows the members itself.
                () => sp.GetService<INodeStanding>()?.StandbyUntil);
        });
        services.AddSingleton<IClusterMembership>(sp => sp.GetRequiredService<MembershipService>());
        services.AddSingleton<IClusterClocks>(sp => sp.GetRequiredService<MembershipService>().Clocks);
        services.AddSingleton(sp => new FailoverMonitor(
            sp.GetRequiredService<ILeaseManager>(), sp.GetRequiredService<MembershipService>(), settings, Time(sp), Logger<FailoverMonitor>(sp)));
        services.AddSingleton(sp => new LeasePlacement(PlacementEngine.Instance, sp.GetService<IPlacementSource>(), sp.GetRequiredService<PlacementOrders>()));
        services.AddSingleton(sp => new PlacementOrders(sp.GetRequiredService<ClusterBuckets>().Placement, settings, Time(sp)));
        services.AddSingleton(sp => new PlacementMoves(sp.GetRequiredService<ClusterBuckets>().Placement, settings, Time(sp)));
        services.AddSingleton(sp => new Rebalancer(
            sp.GetRequiredService<PlacementMoves>(), PlacementEngine.Instance, sp.GetRequiredService<LeasePlacement>(), sp.GetRequiredService<ILeaseManager>(),
            sp.GetRequiredService<MembershipService>(), sp.GetRequiredService<OwnershipService>(), settings, Time(sp), Logger<Rebalancer>(sp)));
        services.AddSingleton(sp =>
        {
            var ownership = new OwnershipService(
                sp.GetRequiredService<LeaseRenewer>(), sp.GetRequiredService<ILeaseManager>(), sp.GetRequiredService<MembershipService>(),
                sp.GetRequiredService<QuorumMonitor>(), settings, Time(sp), Logger<OwnershipService>(sp), sp.GetRequiredService<LeasePlacement>(),
                sp.GetRequiredService<FailoverMonitor>(), sp.GetRequiredService<PlacementMoves>(), sp.GetRequiredService<PlacementOrders>());
            ownership.StandbyTookOver += until => _ = AuditTakeoverAsync(sp, node, until);
            return ownership;
        });
        services.AddSingleton<IOwnership>(sp => sp.GetRequiredService<OwnershipService>());
        services.Replace(ServiceDescriptor.Singleton<IWorkOwnership>(sp => sp.GetRequiredService<OwnershipService>()));
        services.Replace(ServiceDescriptor.Singleton<ILeaseGate>(sp => new ClusterLeaseGate(
            sp.GetRequiredService<LeaseRenewer>(), sp.GetRequiredService<ILeaseManager>(), sp.GetRequiredService<MembershipService>(),
            sp.GetRequiredService<OwnershipService>(), settings, Time(sp))));
        services.AddSingleton(sp => new JoinService(sp.GetRequiredService<ClusterBuckets>().JoinTokens, sp.GetRequiredService<IClusterJoinSecrets>(), Time(sp)));
        services.AddSingleton(sp => new PeerDirectory(
            sp.GetRequiredService<ClusterBuckets>().Nodes, sp.GetService<IClusterPeers>(), sp.GetRequiredService<ClusterNodeIdentity>(), settings, Time(sp),
            Logger<PeerDirectory>(sp)));
        services.AddSingleton<IClusterNodesStatus>(sp => sp.GetRequiredService<PeerDirectory>());
        services.AddSingleton(sp => new NodeRemoval(
            sp.GetRequiredService<PeerDirectory>(), sp.GetService<IClusterPeers>(), sp.GetRequiredService<MembershipService>(),
            sp.GetRequiredService<ClusterBuckets>().Members, sp.GetRequiredService<IAuditSink>(), Logger<NodeRemoval>(sp), sp.GetRequiredService<PlacementOrders>(),
            sp.GetService<IEventLogCopies>()));
        services.AddSingleton(sp => new PlacementControl(
            sp.GetRequiredService<PlacementOrders>(), sp.GetRequiredService<PlacementMoves>(), sp.GetRequiredService<LeasePlacement>(), sp.GetRequiredService<OwnershipService>(),
            sp.GetRequiredService<ILeaseManager>(), sp.GetRequiredService<MembershipService>(), sp.GetRequiredService<IAuditSink>(), Time(sp), Logger<PlacementControl>(sp)));
        services.AddSingleton<IPlacementStatus>(sp => new PlacementStatus(
            sp.GetRequiredService<PlacementOrders>(), sp.GetRequiredService<LeasePlacement>(), sp.GetRequiredService<MembershipService>()));
        services.AddSingleton(sp => new ClusterStepUp(new SingleUseStepUp(sp.GetRequiredService<IAuthenticationService>(), Time(sp))));
        services.AddSingleton(sp => new ClusterJoin(
            sp.GetRequiredService<JoinService>(), sp.GetRequiredService<ClusterNodeIdentity>(), sp.GetRequiredService<ClusterJoinSettings>(),
            () => sp.GetRequiredService<MembershipService>().Members,
            async ct => await sp.GetRequiredService<PeerDirectory>().CountServersAsync(ct).ConfigureAwait(false)
                ?? (await sp.GetRequiredService<IEventLogStatistics>().ReadAsync(ct).ConfigureAwait(false))?.MembersTotal,
            sp.GetRequiredService<PeerDirectory>(),
            sp.GetRequiredService<ISiteCertificateService>(), sp.GetRequiredService<IClusterJoinSecrets>(), sp.GetRequiredService<IAuditSink>(), Time(sp),
            Logger<ClusterJoin>(sp)));
        services.AddSingleton(sp => new ClusterMetrics(
            sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), sp.GetRequiredService<MembershipService>(), sp.GetRequiredService<QuorumMonitor>(),
            sp.GetRequiredService<LeaseRenewer>(), sp.GetRequiredService<OwnershipService>(), sp.GetRequiredService<FailoverMonitor>()));
        services.AddSingleton(sp =>
        {
            _ = sp.GetRequiredService<ClusterMetrics>();
            var nats = sp.GetRequiredService<IEventLogConnectionOptions>();
            return new ClusterRuntime(
                () => nats.Create("watchpoint-cluster"), settings, sp.GetRequiredService<ClusterBuckets>(),
                sp.GetRequiredService<JetStreamLeaseManager>(), sp.GetRequiredService<LeaseRenewer>(), sp.GetRequiredService<MembershipService>(),
                sp.GetRequiredService<OwnershipService>(), sp.GetRequiredService<PeerDirectory>(), sp.GetRequiredService<PlacementMoves>(),
                sp.GetRequiredService<PlacementOrders>(),
                ct => sp.GetRequiredService<Rebalancer>().RunAsync(sp.GetRequiredService<ILeaseGate>(), ct), Time(sp), sp.GetRequiredService<ILogger<ClusterRuntime>>(),
                sp.GetService<IEventLogServers>());
        });
        services.AddSingleton<IFileTransport>(sp =>
        {
            var nats = sp.GetRequiredService<IEventLogConnectionOptions>();
            return new ObjectStoreTransport(() => nats.Create("watchpoint-files"), settings, sp.GetRequiredService<MembershipService>(), Time(sp), Logger<ObjectStoreTransport>(sp));
        });
        services.AddSingleton<IClusterLifecycle>(sp => sp.GetRequiredService<ClusterRuntime>());
        services.AddHealthChecks().AddCheck<ClusterHealthCheck>(HealthCheckName, HealthStatus.Degraded, ["ready"]);
        services.AddSingleton(sp => new ClusterHealthCheck(sp.GetRequiredService<MembershipService>()));
        services.AddSingleton<IApiWriteGate>(sp => new ClusterWriteGate(sp.GetRequiredService<MembershipService>()));
        services.AddSingleton<IClientNodeList>(sp => new ClusterClientNodeList(sp.GetRequiredService<MembershipService>()));
        return services;
    }

    /// <summary>A node the licence does not cover works for the site (spec CLU §4.6): somebody must be able to see that later. A failure is said and stops nothing.</summary>
    private static async Task AuditTakeoverAsync(IServiceProvider services, ClusterNodeOptions node, DateTimeOffset? until)
    {
        try
        {
            if (services.GetService<IAuditSink>() is { } audit)
            {
                await audit.WriteAsync(new AuditRecord(new AuditAction("cluster.standbyTookOver"), AuditOutcome.Success, AuditActor.System("cluster"),
                    [new AuditObjectRef("cluster.node", node.Id.Value)], null,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { name = node.Name, until }), AuditSeverity.Sensitive)).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The takeover counts more than its record.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ClusterLog.LoopFailed(Logger<OwnershipService>(services), "audit", ex);
        }
    }

    private static TimeProvider Time(IServiceProvider sp) => sp.GetRequiredService<TimeProvider>();

    private static ILogger Logger<T>(IServiceProvider sp) => sp.GetRequiredService<ILogger<T>>();

    /// <summary>The runtime identifier as the platforms of a package spell it.</summary>
    private static string CurrentRuntime() =>
        (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
}
