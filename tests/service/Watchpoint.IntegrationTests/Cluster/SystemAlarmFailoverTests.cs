using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Alarms;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.History.Internal;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// System alarms on two nodes of a real cluster (spec ALM §9, CLU §7): their rules live in partitions, which nodes gain and
/// lose while they run, and their events and records in the replicated <c>WP_SYS</c> stream.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialTiming.Name)]
public sealed class SystemAlarmFailoverTests
{
    private const long Mb = 1024 * 1024;
    private const string Kind = "test.lockedOut";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALM_I_023_System_rules_in_partitions_of_different_nodes_all_raise_their_alarm_and_every_node_shows_it()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count + clusterB.OwnedPartitions.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(30), because: "every partition gets an owner", ct: Ct);
        AlarmRule[] rules = [RuleIn(clusterA.OwnedPartitions, "onA"), RuleIn(clusterB.OwnedPartitions, "onB")];
        await using var a = await Node.StartAsync(clusterA, rules, Ct);
        await using var b = await Node.StartAsync(clusterB, rules, Ct);

        await a.RaiseEventAsync(Ct);

        Node[] both = [a, b];
        await Eventually.UntilAsync(() => both.All(n => n.Count("onA") == 1 && n.Count("onB") == 1), timeout: TimeSpan.FromSeconds(30),
            because: "each node raises the alarm of the rule in its partition, and shows the other one", ct: Ct);
        both.ShouldAllBe(n => string.Join(" ", n.Announced.Order()) == "onA:alarm.raised onB:alarm.raised", "each alarm is announced once on every node");
    }

    [Fact]
    public async Task ALM_I_024_A_partition_gained_again_has_the_system_alarms_of_the_time_it_was_elsewhere()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);
        AlarmRule[] rules = [RuleIn(clusterA.OwnedPartitions, "locked")];
        await using var a = await Node.StartAsync(clusterA, rules, Ct);
        await a.RaiseEventAsync(Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 1, timeout: TimeSpan.FromSeconds(30), because: "A raises the alarm", ct: Ct);

        var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await using (var b = await Node.StartAsync(clusterB, rules, Ct))
        {
            // A is cut off: B takes the partition over, with the alarm, and counts the next event.
            nats.Isolate(0);
            await Eventually.UntilAsync(() => clusterB.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);
            await Eventually.UntilAsync(() => b.Count("locked") == 1, timeout: TimeSpan.FromSeconds(30), because: "B knows the alarm A raised", ct: Ct);
            await b.RaiseEventAsync(Ct);
            await Eventually.UntilAsync(() => b.Count("locked") == 2, timeout: TimeSpan.FromSeconds(30), because: "B counts the second event", ct: Ct);

            nats.Isolate(0, cut: false);
            await Eventually.UntilAsync(() => clusterA.Membership.HasQuorum, timeout: TimeSpan.FromSeconds(60), because: "A is back", ct: Ct);
            clusterA.OwnedPartitions.ShouldBeEmpty();
        }

        // B stops: A gains the partition again.
        await clusterB.DisposeAsync();
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "A owns all again", ct: Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 2, timeout: TimeSpan.FromSeconds(30), because: "A knows what B did", ct: Ct);
        await a.RaiseEventAsync(Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 3, timeout: TimeSpan.FromSeconds(30), because: "A counts the third event", ct: Ct);
    }

    private static (Dictionary<string, string?> Settings, PipelineOptions Pipeline) Setup()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        return (ClusterTestNode.Settings("t" + id + "_"), new PipelineOptions
        {
            SubjectPrefix = "t" + id,
            StreamPrefix = "T" + id + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        });
    }

    /// <summary>A system rule whose partition is one of <paramref name="partitions"/>.</summary>
    private static AlarmRule RuleIn(IReadOnlySet<int> partitions, string key)
    {
        var id = AlarmRuleId.From(Guid.CreateVersion7(TimeProvider.System.GetUtcNow().AddDays(-1)));
        while (!partitions.Contains(AlarmFunctions.SystemPartition(id)))
        {
            id = AlarmRuleId.From(Guid.CreateVersion7(TimeProvider.System.GetUtcNow().AddDays(-1)));
        }

        return new AlarmRule
        {
            Id = id,
            Key = key,
            Name = LocalizedName.Of(key),
            Scope = new RuleScope(System: true),
            Trigger = new RuleTrigger.OnEvent(["sysevent:" + Kind], null, new EndMode.Manual()),
            Priority = 600,
            Lifecycle = new LifecyclePolicy(),
        };
    }

    /// <summary>The pipeline and the system alarms of a node.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly ClusterTestNode _cluster;
        private readonly AlarmRuntime _runtime;
        private readonly GlobalSystemAlarmLog _log;
        private readonly SystemAlarmWorker _worker;
        private readonly SystemEventPublisher _events;

        private Node(ClusterTestNode cluster, IReadOnlyList<AlarmRule> stored)
        {
            _cluster = cluster;
            var services = cluster.Services;
            var registry = services.GetRequiredService<ILogRecordTypeRegistry>();
            HistoryJson.RegisterKinds(registry);
            var catalogue = new SystemEventCatalogue();
            catalogue.Register(SystemEventDefinition.Create(Kind, Severity.Warning, []));
            _events = new SystemEventPublisher(catalogue, services.GetRequiredService<IEventLogWriter>(), registry, TimeProvider.System);

            var none = new NoDevices();
            var compiler = new RuleCompiler(new ServiceCollection().AddWatchpointExpressions().BuildServiceProvider().GetRequiredService<IExpressionCompiler>(), none);
            var rules = new RuleSet();
            rules.Replace(RuleIndex.Build([.. stored.Select(r => compiler.Compile(r).Compiled!)]));
            var evaluators = new AlarmEvaluators(() => new RuleEvaluator(() => rules.Index, new ScopeResolver(none), new OverrideResolver(none), none, none, none, SiteTimeZone.FromIana("UTC").Value));
            var codec = new AlarmRecordCodec(registry);
            codec.Register();
            _log = new GlobalSystemAlarmLog(services.GetRequiredService<IEventLogWriter>(), cluster.Ownership);
            _runtime = new AlarmRuntime(rules, codec, registry, _log);
            _runtime.Transitioned += t => Announced.Enqueue($"{t.Alarm.RuleKey}:{t.Kind}");
            var processor = new SystemAlarmProcessor(rules, evaluators, _runtime, new PipelineAlarmPartitions(services.GetRequiredService<IPartitionDispatcher>()), cluster.Ownership);
            _worker = new SystemAlarmWorker(services.GetRequiredService<ILogConsumerFactory>(), services.GetRequiredService<IEventLogReader>(), registry, processor, _log,
                services.GetRequiredService<ILoggerFactory>().CreateLogger<SystemAlarmWorker>(), cluster.Ownership);
        }

        public static async Task<Node> StartAsync(ClusterTestNode cluster, IReadOnlyList<AlarmRule> rules, CancellationToken ct)
        {
            var node = new Node(cluster, rules);
            await cluster.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(ct);
            await node._log.StartAsync(ct);
            await node._worker.StartAsync(ct);
            return node;
        }

        /// <summary>What the live lists of this node got.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Announced { get; } = [];

        /// <summary>The occurrences of the alarm of a rule on this node; 0 without one.</summary>
        public int Count(string rule) => _runtime.Partitions.SelectMany(p => p.All).SingleOrDefault(a => a.RuleKey == rule)?.Count ?? 0;

        public ValueTask RaiseEventAsync(CancellationToken ct) => _events.PublishAsync(Kind, new Dictionary<string, WpValue>(), null, RecordOrigin.System, ct);

        public async ValueTask DisposeAsync()
        {
            await _worker.StopAsync(CancellationToken.None);
            await _log.StopAsync(CancellationToken.None);
            _worker.Dispose();
            _log.Dispose();
        }
    }

    private sealed class NoDevices : IRuleEnvironment, IDeviceFactsSource, IAlarmDeviceSource, ICalendarProbe
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlySet<string> Calendars => new HashSet<string>();

        public long Revision => 0;

        public IReadOnlyList<DeviceTypeDefinition> TypesInScope(RuleScope scope) => [];

        public bool TryGetEvent(string kind, IReadOnlyList<DeviceTypeDefinition> types, out EventDefinition? definition)
        {
            definition = null;
            return kind == "sysevent:" + Kind;
        }

        public bool ProcedureExists(ProcedureId id) => false;

        public DeviceFacts? Find(DeviceId id) => null;

        public IEnumerable<DeviceFacts> All() => [];

        IExprObject? IAlarmDeviceSource.Find(DeviceId id, DateTimeOffset at) => null;

        public IReadOnlyList<WpValue> LinkedState(DeviceId device, string linkKind, string propertyPath) => [];

        public bool IsServerUnavailable(DeviceId device) => false;

        public bool IsActive(string calendar, DateTimeOffset at) => false;

        public bool Exists(string calendar) => false;
    }
}
