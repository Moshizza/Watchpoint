using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Host.Nats;
using Watchpoint.Hosting;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Secrets.Contracts;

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
        services.AddSingleton<INodeLoadSource>(sp => new ClusterLoadSource(sp.GetService<IClusterMembership>(), sp.GetRequiredService<ILiveHubControl>()));
        services.AddSingleton<IIntegrationHealthSource>(sp => new IntegrationSource(sp.GetService<IConnectionManager>(), sp.GetService<IHostRegistry>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IClockOffsetSource>(sp => new ClockSource(sp.GetService<IClusterClocks>()));
        services.AddSingleton<ISystemClockSource>(sp => new SystemClockSource(sp.GetRequiredService<ILicenceGate>()));
        services.AddSingleton<ILicenceCountSource>(sp => new LicenceCountSource(sp.GetRequiredService<ILicenceGate>()));
        services.AddSingleton<IClusterHealthSource>(sp => new ClusterSource(
            sp.GetService<IClusterNodesStatus>(), sp.GetService<IEventLogCopies>(), sp.GetService<IFirstNodeStatus>(),
            sp.GetService<IPlacementStatus>(), sp.GetService<IClusterMembership>(), sp.GetService<IConnectionManager>(), sp.GetService<IEventLogLeader>()));
        services.AddSingleton<ISiteHealthSource>(sp => new SiteSource(sp.GetRequiredService<Watchpoint.Registry.Contracts.IRegistryReader>(), sp.GetRequiredService<NodeSettings>()));
        services.AddSingleton<ICalendarHealthSource>(sp => new CalendarSource(sp.GetService<ICalendarFaults>()));
        services.AddSingleton<INotificationHealthSource>(sp => new NotificationSource(sp.GetService<INotificationStatistics>(), sp.GetService<Watchpoint.Notifications.Contracts.Rosters.IRosterStatus>(), sp.GetService<INotificationQuotaStatus>(), sp.GetService<IModemStatus>()));
        services.AddSingleton<IAlarmNotifierHealthSource>(sp => new AlarmNotifierSource(() => sp.GetService<Watchpoint.Alarms.Contracts.IAlarmNotifierStatus>()));
        services.AddSingleton<IFilesHealthSource>(sp => new FilesSource(sp.GetRequiredService<IFileStatistics>(), sp.GetService<IClusterMembership>(), sp.GetService<IClusterNodesStatus>()));
        services.AddSingleton<IPdfHealthSource>(sp => new PdfSource(sp));
        services.AddSingleton<IExportFolderHealthSource>(sp => new ExportFolderSource(sp));
        services.AddSingleton<IVideoHealthSource>(sp => new VideoSource(node.Node.Id, sp.GetService<Watchpoint.Video.Contracts.IVideoGateways>()));
        services.AddSingleton<IFederationHealthSource>(sp => new FederationSource(sp.GetService<IFederationLinks>(), sp.GetService<IFederationConnections>()));
        services.AddSingleton<ILicenceHealthSource>(sp => new LicenceSource(sp.GetRequiredService<ILicenceGate>()));
        var snapshotInterval = Watchpoint.State.StateModule.SnapshotInterval(context.Configuration);
        var bundled = node.Nats.Mode == NatsMode.Bundled;
        services.AddSingleton<IEventLogHealthSource>(sp => new EventLogSource(sp.GetRequiredService<IEventLogStatistics>(), snapshotInterval,
            () => bundled ? sp.GetService<NatsProcessSpecFactory>()?.MaxFileStoreBytes : null,
            sp.GetService<Watchpoint.State.Contracts.ILostRecordsStatus>(), sp.GetService<IEventLogIdentity>(), sp.GetRequiredService<EventLogWritingWatch>()));
        services.AddSingleton<EventLogWritingWatch>();
        services.AddHostedService(sp => sp.GetRequiredService<EventLogWritingWatch>());
        services.AddSingleton<IPipelineHealthSource>(sp => new PipelineSource(sp.GetRequiredService<IPipelineStatistics>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetService<IRegistryCatchUp>() is { HasOtherNodes: true } ? sp.GetService<IRecordsAside>() : null));
        services.AddSingleton<ISecurityHealthSource>(sp => new SecuritySource(
            () => Program.ServerCertificate(node, sp), () => sp.GetRequiredService<ISiteCertificateService>().GetCaCertificate(),
            sp.GetRequiredService<IIdentityProviderStore>().ListAsync, sp.GetRequiredService<IAuditStatistics>(),
            sp.GetRequiredService<IIdentityStatistics>(), sp.GetRequiredService<TimeProvider>(), [.. sp.GetServices<IAuditQueueStatistics>()]));
        Watchpoint.Health.HealthModule.AddWatchpointHealth(services, Path.Combine(context.Paths.Data, "diagnostics"),
            Volumes(context.Paths.Data, context.Paths.Logs, node.Nats));
        services.AddStartupTask<HealthStartupTask>();
        services.AddStartupTask<HealthStartTask>();
    }

    /// <summary>The folders whose free disk space is watched: a full disk of the event log stops the site (PIP §5.1), also when it has one of its own.</summary>
    internal static IReadOnlyList<string> Volumes(string data, string logs, NatsSection nats) =>
        [.. new[] { data, logs, nats.Mode == NatsMode.Bundled && !string.IsNullOrWhiteSpace(nats.StorePath) ? nats.StorePath : data }.Distinct(StringComparer.Ordinal)];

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

    /// <summary>The devices, connections and partitions this node owns (cluster heartbeat load) and the client sessions connected to it.</summary>
    private sealed class ClusterLoadSource(IClusterMembership? membership, ILiveHubControl live) : INodeLoadSource
    {
        public NodeLoadSample Sample()
        {
            var load = membership?.Members.FirstOrDefault(m => m.Id == membership.Self)?.Load ?? NodeLoad.Empty;
            return new NodeLoadSample(load.Devices, load.Connections, load.Partitions, live.ConnectedSessions);
        }
    }

    /// <summary>The links to other sites that should be connected (spec FED §5).</summary>
    private sealed class FederationSource(IFederationLinks? links, IFederationConnections? connections) : IFederationHealthSource
    {
        public async ValueTask<IReadOnlyList<FederationLinkSample>> LinksAsync(CancellationToken ct)
        {
            var paired = links?.All.Where(l => l.Status == FederationLinkStatus.Paired).ToList();
            if (paired is not { Count: > 0 })
            {
                return [];
            }

            var known = (await connections!.ReadAsync(ct)).ToDictionary(c => c.Link);
            return [.. paired.Select(l => known.GetValueOrDefault(l.Id) is { } c
                ? new FederationLinkSample(l.Id.Value, l.Name, c.Connected, c.Since, c.Reason, c.ClockDifference)
                : new FederationLinkSample(l.Id.Value, l.Name, false, l.PairedAt ?? l.CreatedAt, null, null))];
        }
    }

    /// <summary>The media gateway of this node (spec VID §4); none when go2rtc is not installed.</summary>
    private sealed class VideoSource(Guid node, Watchpoint.Video.Contracts.IVideoGateways? gateways) : IVideoHealthSource
    {
        public ValueTask<IReadOnlyList<GatewaySample>> GatewaysAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<GatewaySample>>(
            [.. (gateways?.List() ?? []).Where(g => !g.Starting).Select(g => new GatewaySample(node, g.Node, g.Up, g.Streams, g.FailuresLastHour, ForcedRestarts: g.ForcedRestarts))]);
    }

    /// <summary>The PDF documents of reports (spec RPT §6.3).</summary>
    private sealed class PdfSource(IServiceProvider services) : IPdfHealthSource
    {
        public PdfSample Sample() => new(Watchpoint.Reports.ReportsModule.PdfInstalled(services), Watchpoint.Reports.ReportsModule.PdfProblem(services));
    }

    /// <summary>The export folders of reports (spec RPT §8.6).</summary>
    private sealed class ExportFolderSource(IServiceProvider services) : IExportFolderHealthSource
    {
        public IReadOnlyList<ExportFolderSample> Sample() =>
            [.. Watchpoint.Reports.ReportsModule.ExportFolders(services).Select(f => new ExportFolderSample(f.Name, f.Problem?["reports.export.".Length..]))];
    }

    /// <summary>The licence state and quota usage (spec LIC) as the licence collector reads them.</summary>
    internal sealed class FilesSource(IFileStatistics files, IClusterMembership? membership = null, IClusterNodesStatus? cluster = null) : IFilesHealthSource
    {
        public FileCopiesSample? Copies => files.Copies is { } copies ? new FileCopiesSample(copies.Problem) : null;

        public async ValueTask<FilesSample> SampleAsync(CancellationToken ct)
        {
            var statistics = await files.SampleAsync(ct).ConfigureAwait(false);
            return new FilesSample([.. statistics.Categories.Select(c => new FileCategorySample(c.Category, c.UsedBytes, c.QuotaBytes))],
                statistics.IntegrityIssues, statistics.CopiesMissing ?? 0, statistics.Problem)
            {
                CopiesAlone = statistics.CopiesAlone,
                CopiesLeftOut = statistics.CopiesLeftOut,
                Unknown = statistics.Unknown,
                UnknownUntil = statistics.UnknownUntil,
                OpenPurges = [.. statistics.OpenPurges.Select(NodeOf).OfType<OpenPurgesSample>()],
            };
        }

        /// <summary>A removed node is said until its removal is acknowledged: that also means that somebody looks after its disk.</summary>
        private OpenPurgesSample? NodeOf(OpenPurges open)
        {
            var id = open.Node.Value;
            return cluster?.Unacknowledged.FirstOrDefault(n => n.Id == id) is { } removed ? new OpenPurgesSample(id, removed.Name, open.Contents, true)
                : membership?.Members.FirstOrDefault(m => m.Id == open.Node && m.State != NodeState.Left) is { } member ? new OpenPurgesSample(id, member.Name, open.Contents, false)
                : null;
        }
    }

    internal sealed class LicenceSource(ILicenceGate gate) : ILicenceHealthSource
    {
        public LicenceSample Sample()
        {
            var status = gate.Status;
            var state = status.State switch
            {
                LicenceState.Grace when status.Issues.Any(i => i.Kind == LicenceIssueKind.Tampered) => LicenceHealthState.Tampered,
                LicenceState.Grace when status.Issues.Any(i => i.Kind == LicenceIssueKind.Unverifiable) => LicenceHealthState.Unverifiable,
                LicenceState.Grace when status.Issues.Any(i => i.Kind == LicenceIssueKind.StateUnknown) => LicenceHealthState.Unknown,
                LicenceState.Grace => LicenceHealthState.Grace,
                LicenceState.Trial when status.Issues.Any(i => i.Kind == LicenceIssueKind.TrialEnding) => LicenceHealthState.TrialEnding,
                // An imported trial or demo has the days of grace of every licence after its end.
                LicenceState.Licensed when status.Issues.Any(i => i.Kind is LicenceIssueKind.TermEnding or LicenceIssueKind.TrialEnding) =>
                    status.EndIsForEverybody ? LicenceHealthState.TermEnding : LicenceHealthState.TermAnnounced,
                LicenceState.Restricted or LicenceState.Unlicensed => LicenceHealthState.Restricted,
                _ => LicenceHealthState.Valid,
            };
            var graceUntil = state is LicenceHealthState.TrialEnding or LicenceHealthState.TermEnding or LicenceHealthState.TermAnnounced
                ? status.Licence?.ValidUntil ?? default
                : status.Issues.Select(i => i.GraceUntil).OfType<DateTimeOffset>().DefaultIfEmpty().Min();
            var quotas = Enum.GetValues<QuotaName>()
                .Select(q => gate.CheckQuota(q, 0))
                .Where(c => c.Limit is > 0)
                .Select(c => new QuotaUsageSample(Camel(c.Quota.ToString()), (long)Math.Ceiling(c.Used), (long)c.Limit!.Value))
                .ToList();
            return new LicenceSample(state, graceUntil == default ? null : graceUntil, quotas);
        }
    }

    /// <summary>The notifications (spec NOT §7) as their collector reads them.</summary>
    internal sealed class NotificationSource(INotificationStatistics? statistics, Watchpoint.Notifications.Contracts.Rosters.IRosterStatus? rosters, INotificationQuotaStatus? quotas,
        IModemStatus? modems) : INotificationHealthSource
    {
        public async ValueTask<NotificationSample> SampleAsync(DateTimeOffset since, CancellationToken ct)
        {
            var found = statistics is null ? new UnreachedNotifications(0, null) : await statistics.UnreachedAsync(since, ct).ConfigureAwait(false);
            var use = quotas is null ? null : await quotas.QuotaUseAsync(since, ct).ConfigureAwait(false);
            return new NotificationSample(found.Count, found.Latest, rosters is null ? [] : await rosters.WithoutFallbackAsync(ct).ConfigureAwait(false),
                use is null ? null : new NotificationQuotaSample(use.Waiting, use.Refused, use.Exceeded),
                modems is null ? null : [.. (await modems.ModemsAsync(ct).ConfigureAwait(false)).Select(m => new NotificationModemSample(m.Channel, m.Status, m.Signal))]);
        }
    }

    /// <summary>The reader of the alarm records (spec ALM §14.1) as the notifications collector reads it.</summary>
    internal sealed class AlarmNotifierSource(Func<Watchpoint.Alarms.Contracts.IAlarmNotifierStatus?> status) : IAlarmNotifierHealthSource
    {
        public TimeSpan? Behind => status()?.Behind;
    }

    /// <summary>The site of the registry (spec REG §4 R1) and that of the settings, as the configuration collector reads them.</summary>
    internal sealed class SiteSource(Watchpoint.Registry.Contracts.IRegistryReader registry, NodeSettings settings) : ISiteHealthSource
    {
        public OtherSiteSample? Sample() => registry.Site.Id.Value is var stored && stored != settings.Site.Id ? new OtherSiteSample(stored, settings.Site.Id) : null;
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

    /// <summary>The event log (spec PIP §5.1) as the event log collector reads it.</summary>
    internal sealed class EventLogSource(IEventLogStatistics statistics, TimeSpan snapshotInterval, Func<long?> bundledStoreLimit,
        Watchpoint.State.Contracts.ILostRecordsStatus? lost = null, IEventLogIdentity? identity = null, EventLogWritingWatch? writing = null) : IEventLogHealthSource
    {
        public EventLogWritingSample? Writing => writing?.Sample;

        public IReadOnlyList<ReplacedStreamSample> Replaced =>
            identity is null ? [] : [.. identity.Unacknowledged.Select(r => new ReplacedStreamSample(r.Stream, r.Generation, r.NewestHad, r.NewestNow))];

        public Task<bool> AcknowledgeReplacedAsync(string stream, int generation, string by, CancellationToken ct) =>
            identity?.AcknowledgeAsync(stream, generation, by, ct) ?? Task.FromResult(false);

        public async ValueTask<EventLogSample?> SampleAsync(CancellationToken ct)
        {
            if (await statistics.ReadAsync(ct).ConfigureAwait(false) is not { } s)
            {
                return null;
            }

            // An account without a limit of its own is bounded by the bundled server's store; with copies on several
            // servers the usage cannot be held against one server's limit, so it stays unknown.
            var max = s.StorageMaxBytes ?? (s.MembersTotal == 1 ? bundledStoreLimit() : null);
            return new EventLogSample(s.MembersUp, s.MembersTotal, s.StorageUsedBytes, max,
                [.. s.Consumers.Select(c => new ConsumerLagSample(c.Consumer, c.Lag))],
                s.ReservedBytes, s.IngestBytesPerSecond, s.Retention, snapshotInterval, s.AtFloor, lost?.Pending ?? false);
        }
    }

    /// <summary>The clocks of the other nodes of the cluster.</summary>
    internal sealed class ClockSource(IClusterClocks? clocks) : IClockOffsetSource
    {
        public ValueTask<IReadOnlyList<ClockOffsetSample>> OffsetsAsync(CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<ClockOffsetSample>>(clocks is null ? [] : [.. clocks.Offsets.Select(o => new ClockOffsetSample(o.Node, Math.Round(o.Offset.TotalSeconds, 3)))]);
    }

    /// <summary>What the licensing module found out about the clock of this node.</summary>
    internal sealed class SystemClockSource(ILicenceGate gate) : ISystemClockSource
    {
        public SystemClockSample? Sample() => gate.Status.Issues
            .Select(i => (i.Details.GetValueOrDefault("clockUtc"), i.Kind switch
            {
                LicenceIssueKind.ClockRollback => i.Details.GetValueOrDefault("maxSeenUtc"),
                LicenceIssueKind.ClockAhead => i.Details.GetValueOrDefault("expectedUtc"),
                _ => null,
            }) is (DateTimeOffset clock, DateTimeOffset expected) ? new SystemClockSample(clock, expected) : null)
            .FirstOrDefault(s => s is not null);
    }

    /// <summary>What the licensing module found out about the count of this node.</summary>
    internal sealed class LicenceCountSource(ILicenceGate gate) : ILicenceCountSource
    {
        public LicenceCountSample? Sample() => gate.Status.Issues.FirstOrDefault(i => i.Kind == LicenceIssueKind.CountsDiffer) is { } issue
            && (issue.Details.GetValueOrDefault("first"), issue.Details.GetValueOrDefault("second")) is (decimal here, decimal stored) ? new LicenceCountSample(here, stored) : null;
    }

    /// <summary>The servers, the removed nodes and the pins of the cluster.</summary>
    internal sealed class ClusterSource(
        IClusterNodesStatus? cluster, IEventLogCopies? copies = null, IFirstNodeStatus? firstNode = null, IPlacementStatus? placement = null,
        IClusterMembership? membership = null, IConnectionManager? connections = null, IEventLogLeader? leader = null) : IClusterHealthSource
    {
        public bool IsDrained => placement?.IsDrained == true;

        public LogLeaderSample? LogLeader => leader is null ? null : new LogLeaderSample(leader.MissingSince);

        public bool IsDrainedAlone => placement?.IsDrainedAlone == true;

        public FirstNodeSample? FirstNode => firstNode is { Problem: null, OldLogBytes: null } or null
            ? null
            : new FirstNodeSample(firstNode.Problem is not null, firstNode.Problem?.NeededBytes, firstNode.Problem?.FreeBytes, firstNode.OldLogBytes);

        public async ValueTask<ClusterSample?> SampleAsync(CancellationToken ct) => cluster is null
            ? null
            : new ClusterSample(await cluster.CountServersAsync(ct).ConfigureAwait(false), [.. cluster.Unacknowledged.Select(n => new RemovedNodeSample(n.Id, n.Name, n.RemovedAt))],
                copies?.Latest?.Fewest,
                [.. (membership?.Members ?? []).Where(m => m is { State: NodeState.Standby or NodeState.Draining or NodeState.Drained, StandbyUntil: not null }).Select(m => new StandbyNodeSample(m.Id.Value, m.Name, m.StandbyUntil!.Value))])
            {
                UnmetPins = [.. UnmetPins()],
                MixedVersions = MixedVersions(membership?.Members ?? []),
                NotToStop = NotToStop(membership?.Members ?? [], copies?.Latest),
                OnlyLog = OnlyLog(membership?.Members ?? [], copies?.Latest),
            };

        /// <summary>The node whose server has the whole event log although there are others (CLU §4.5).</summary>
        internal static string? OnlyLog(IReadOnlyList<NodeInfo> members, LogCopies? copies) =>
            copies is { Servers: 1, Answering.Count: 1 } && members.Count(m => m.State != NodeState.Left) > 1
                ? members.FirstOrDefault(m => copies.NodeServers.GetValueOrDefault(m.Id.Value) == copies.Answering.First())?.Name
                : null;

        /// <summary>Who is drained and may not be stopped: the same answer as <c>GET /api/v1/cluster</c> gives (CLU §10).</summary>
        internal static IReadOnlyList<NotToStopSample> NotToStop(IReadOnlyList<NodeInfo> members, LogCopies? copies) =>
            [.. members.Where(m => m.State is NodeState.Draining or NodeState.Drained).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(m => (Node: m, Stop: NodeStop.Of(copies, m.Id.Value)))
                .Where(n => !n.Stop.Safe)
                .Select(n => new NotToStopSample(n.Node.Id.Value, n.Node.Name, n.Stop.Reason!))];

        /// <summary>A node that has left says nothing; one that is out of reach may be in the middle of its update.</summary>
        internal static IReadOnlyList<string> MixedVersions(IReadOnlyList<NodeInfo> members)
        {
            var nodes = members.Where(m => m.State != NodeState.Left).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return nodes.DistinctBy(m => m.Version).Count() < 2 ? [] : [.. nodes.Select(m => $"{m.Name} ({m.Version})")];
        }

        /// <summary>The pin of a connection that was deleted or is switched off says nothing.</summary>
        private IEnumerable<UnmetPinSample> UnmetPins()
        {
            foreach (var pin in placement?.Pins.Where(p => !p.Counts) ?? [])
            {
                if (connections?.Get(ConnectionId.From(pin.Connection)).TryGetValue(out var connection, out _) == true && connection!.Enabled)
                {
                    yield return new UnmetPinSample(pin.Connection, connection.Name.Default, membership?.Members.FirstOrDefault(m => m.Id.Value == pin.Node)?.Name ?? pin.Node.ToString("D"));
                }
            }
        }
    }

    /// <summary>The pipeline counters of this node as rates since the last snapshot.</summary>
    internal sealed class PipelineSource(IPipelineStatistics statistics, TimeProvider time, IRecordsAside? aside = null) : IPipelineHealthSource
    {
        private (long At, long Observations, long Coalesced)? _last;

        public PipelineSample Sample()
        {
            var s = statistics.Read();
            var now = time.GetTimestamp();
            var (rate, coalesced) = _last is { } last && time.GetElapsedTime(last.At, now) is { TotalSeconds: > 0 } span
                ? ((s.Observations - last.Observations) / span.TotalSeconds, s.Coalesced - last.Coalesced)
                : (0, 0);
            _last = (now, s.Observations, s.Coalesced);
            // The quota of a connection coalesces and holds back; it drops nothing.
            return new PipelineSample(rate, s.LatencyP95Ms, s.Backlog, coalesced, null, s.SideEffectQueues,
                aside is null ? null : new AsideSample(aside.Count, aside.WaitingSince, aside.IsFull));
        }
    }

    /// <summary>
    /// The certificates, the audit chain and the refused sign-ins. The CA certificates of the directories are read every five
    /// minutes. A pinned key has no expiry date to watch.
    /// </summary>
    internal sealed class SecuritySource(
        Func<X509Certificate2> server,
        Func<X509Certificate2> ca,
        Func<CancellationToken, Task<IReadOnlyList<IdentityProvider>>> providers,
        IAuditStatistics audit,
        IIdentityStatistics identity,
        TimeProvider time,
        IReadOnlyList<IAuditQueueStatistics> queues) : ISecurityHealthSource
    {
        private static readonly TimeSpan _refresh = TimeSpan.FromMinutes(5);
        private IReadOnlyList<CertificateSample>? _directories;
        private long _readAt;

        public async ValueTask<SecuritySample> SampleAsync(CancellationToken ct)
        {
            if (_directories is null || time.GetElapsedTime(_readAt) >= _refresh)
            {
                try
                {
                    _directories = [.. (await providers(ct).ConfigureAwait(false)).SelectMany(Directory)];
                    _readAt = time.GetTimestamp();
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // The database is its own health item; what was read last still counts.
                }
            }

            return new SecuritySample(
                [Read("node", server, ofNode: true), Read("ca", ca, ofNode: false), .. _directories ?? [new CertificateSample("ldap", "?", null)]],
                audit.ChainValid, identity.FailedSignInsLastHour(), Backlog());
        }

        private AuditBacklogSample Backlog()
        {
            // Some modules have a queue of their own before the one of the audit: together they are what is not in the trail yet.
            var taken = audit.Backlog;
            var queued = queues.Select(q => q.Read()).ToList();
            return new AuditBacklogSample(taken.Waiting + queued.Sum(q => q.Waiting), queued.Select(q => q.Since).Append(taken.Since).Min(), taken.InFiles, queued.Sum(q => q.Lost));
        }

        private static CertificateSample Read(string name, Func<X509Certificate2> certificate, bool ofNode)
        {
            try
            {
                var found = certificate();
                return new CertificateSample(name, found.Subject, found.NotAfter.ToUniversalTime(), ofNode);
            }
            catch (Exception e) when (e is CryptographicException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return new CertificateSample(name, "?", null, ofNode);
            }
        }

        /// <summary>The CA certificate of a directory that expires first: the chain must end in one of them.</summary>
        private static IEnumerable<CertificateSample> Directory(IdentityProvider provider)
        {
            if (!provider.Enabled || provider.Ldap?.CaCertificatePem is not { Length: > 0 } pem)
            {
                yield break;
            }

            var roots = new X509Certificate2Collection();
            try
            {
                roots.ImportFromPem(pem);
            }
            catch (CryptographicException)
            {
                roots.Clear();
            }

            var first = roots.OrderBy(c => c.NotAfter).FirstOrDefault();
            yield return new CertificateSample($"ldap.{provider.Id:N}", first?.Subject ?? "?", first?.NotAfter.ToUniversalTime(),
                Title: $"LDAP CA {provider.Name}");
            foreach (var certificate in roots)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>The connections and integration hosts (spec IRT, IHO) as the integrations collector reads them.</summary>
    internal sealed class IntegrationSource(IConnectionManager? connections, IHostRegistry? hosts, TimeProvider time) : IIntegrationHealthSource
    {
        public IReadOnlyList<ConnectionSample> Connections() => connections is null ? [] :
        [
            .. connections.List().Select(c => (Connection: c, Status: connections.GetStatus(c.Id)))
                .Where(x => x.Status.State is not (ConnectionState.Configured or ConnectionState.Disabled))
                .Select(x => new ConnectionSample(x.Connection.Id.Value, x.Connection.Name.Default, Map(x.Status.State), x.Status.Since, x.Status.Reason?.Key, x.Status.Flooding, x.Status.Silent,
                    x.Status.Losses?.Count ?? 0, x.Status.Losses?.LastAt)),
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
