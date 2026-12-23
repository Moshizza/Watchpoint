using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Shouldly;
using Watchpoint.Events.Internal;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// The events of the site-wide health items on a real cluster (spec HLT §6): singleton lease, snapshots on core NATS and the
/// replicated <c>WP_SYS</c> stream.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "HLT")]
[Collection(SerialTiming.Name)]
public sealed class SiteHealthFailoverTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HLT_I_001_Site_wide_events_are_in_the_log_once_across_the_loss_and_the_return_of_the_reporting_node()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var id = Guid.NewGuid().ToString("N")[..8];
        var settings = ClusterTestNode.Settings("t" + id + "_");
        var pipeline = new PipelineOptions
        {
            SubjectPrefix = "t" + id,
            StreamPrefix = "T" + id + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        var state = new ConcurrentDictionary<string, HealthStatus> { ["licence"] = HealthStatus.Ok, ["db"] = HealthStatus.Ok };
        await using var a = await Node.StartAsync("a", clusterA, state, Ct);
        await using var b = await Node.StartAsync("b", clusterB, state, Ct);
        var clock = 0;

        // Snapshots every half second, ten seconds apart on the nodes' clocks; an unreachable log makes one wait.
        async Task RunUntilAsync(Func<bool> condition, string because)
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!condition())
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, because);
                clock += 10;
                await Task.WhenAll(a.TickAsync(clock, Ct), b.TickAsync(clock + 1, Ct));
                await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
            }
        }

        await RunUntilAsync(() => (a.Reports || b.Reports) && clock >= 40, "a node reports");
        var (first, second, server) = a.Reports ? (a, b, 0) : (b, a, 1);
        second.Reports.ShouldBeFalse("one lease");
        state["licence"] = HealthStatus.Error;
        var until = clock + 30;
        await RunUntilAsync(() => clock >= until, "both nodes measured the fault");
        (await EventsAsync(second, Ct)).ShouldBe([("health.error", "licence")]);

        // The reporting node is cut off with its server (without the server it would use another one). What changes before the lease expires is seen by the other node.
        nats.Isolate(server);
        state["db"] = HealthStatus.Error;
        state["licence"] = HealthStatus.Ok;
        await RunUntilAsync(() => second.Reports, "the other node takes the lease");
        until = clock + 30;
        await RunUntilAsync(() => clock >= until, "the other node reported");

        // It comes back and reports nothing that is known.
        nats.Isolate(server, cut: false);
        await RunUntilAsync(() => first.Cluster.Membership.HasQuorum, "the node is back");
        until = clock + 60;
        await RunUntilAsync(() => clock >= until, "both nodes run again");

        (await EventsAsync(second, Ct)).ShouldBe([("health.error", "licence"), ("health.error", "db"), ("health.recovered", "licence")], ignoreOrder: true);
        first.Reports.ShouldBeFalse();
    }

    [Fact]
    public async Task HLT_I_002_A_snapshot_does_not_wait_for_a_lost_NATS_connection()
    {
        await using var nats = await NatsTestCluster.StartAsync(1, Ct);
        var opts = NatsOpts.Default with { Url = nats.ClientUrl(0) };
        var (a, b) = (Snapshot("a"), Snapshot("b"));
        using var sender = new NatsHealthSnapshotChannel(() => opts, a.Node.Id, NullLogger<NatsHealthSnapshotChannel>.Instance);
        using var receiver = new NatsHealthSnapshotChannel(() => opts, b.Node.Id, NullLogger<NatsHealthSnapshotChannel>.Instance);
        var (own, arrived) = (0, 0);
        using var ownSubscription = sender.Subscribe(_ => own++);
        using var subscription = receiver.Subscribe(_ => Interlocked.Increment(ref arrived));
        await sender.StartAsync(Ct);
        await receiver.StartAsync(Ct);
        await Eventually.UntilAsync(async () =>
        {
            await sender.PublishAsync(a, Ct);
            return Volatile.Read(ref arrived) > 0;
        }, because: "snapshots arrive while NATS runs", ct: Ct);

        // For longer than the client takes to notice: every snapshot returns, and this node's own dashboard gets it.
        nats.Kill(0);
        var before = own;
        for (var i = 0; i < 6; i++)
        {
            await sender.PublishAsync(a, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        }

        (own - before).ShouldBe(6);
        await sender.StopAsync(Ct);
        await receiver.StopAsync(Ct);
    }

    private static NodeHealthSnapshot Snapshot(string name) => new(new HealthNode(Guid.CreateVersion7(), name, []), DateTimeOffset.UnixEpoch, []);

    private static async Task<List<(string Kind, string Item)>> EventsAsync(Node node, CancellationToken ct)
    {
        var events = new List<(string, string)>();
        await foreach (var record in node.Cluster.Services.GetRequiredService<IEventLogReader>().ReadGlobalAsync(LogStream.Sys, 0, ct))
        {
            if (record.Envelope.Kind == HistoryRecordKinds.SysEvent)
            {
                var body = record.BodyAs<SysEventBody>(node.Cluster.Services.GetRequiredService<ILogRecordTypeRegistry>());
                events.Add((body.Kind, body.Payload["item"].AsString()));
            }
        }

        return events;
    }

    /// <summary>The health part of a node on the pipeline and the leases of a cluster node.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly NatsHealthSnapshotChannel _channel;
        private readonly SiteHealthReporter _reporter;
        private readonly NodeHealthMonitor _monitor;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _reporting;

        private Node(string name, ClusterTestNode cluster, IReadOnlyDictionary<string, HealthStatus> state)
        {
            Cluster = cluster;
            var services = cluster.Services;
            var loggers = services.GetRequiredService<ILoggerFactory>();
            var registry = services.GetRequiredService<ILogRecordTypeRegistry>();
            HistoryJson.RegisterKinds(registry);
            var catalogue = new SystemEventCatalogue();
            foreach (var definition in HealthEventKinds.Definitions)
            {
                catalogue.Register(definition);
            }

            var events = new SystemEventPublisher(catalogue, services.GetRequiredService<IEventLogWriter>(), registry, TimeProvider.System);
            var self = new HealthNode(cluster.Id.Value, name, []);
            var nats = services.GetRequiredService<IEventLogConnectionOptions>();
            _channel = new NatsHealthSnapshotChannel(() => nats.Create("health"), self.Id, loggers.CreateLogger<NatsHealthSnapshotChannel>());
            var evaluator = new ThresholdEvaluator(() => ThresholdSet.Defaults);
            _reporter = new SiteHealthReporter(self, services.GetRequiredService<ILeaseGate>(), _channel,
                () => [.. cluster.Membership.Members.Select(m => new HealthNode(m.Id.Value, m.Name, []))], evaluator, events, TimeProvider.System,
                loggers.CreateLogger<SiteHealthReporter>());
            _monitor = new NodeHealthMonitor(self, [new Collector(state)], evaluator, _channel, [], [], loggers.CreateLogger<NodeHealthMonitor>(), _reporter);
            _reporting = _reporter.RunAsync(_stop.Token);
        }

        public ClusterTestNode Cluster { get; }

        public bool Reports => _reporter.HoldsLease;

        public static async Task<Node> StartAsync(string name, ClusterTestNode cluster, IReadOnlyDictionary<string, HealthStatus> state, CancellationToken ct)
        {
            var node = new Node(name, cluster, state);
            await node._channel.StartAsync(ct);
            return node;
        }

        public Task<NodeHealthSnapshot> TickAsync(int seconds, CancellationToken ct) => _monitor.RunOnceAsync(new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero).AddSeconds(seconds), ct);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _reporting;
            await _channel.StopAsync(CancellationToken.None);
            _reporter.Dispose();
            _monitor.Dispose();
            _channel.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class Collector(IReadOnlyDictionary<string, HealthStatus> state) : IHealthCollector
    {
        public string Name => "site";

        public string Category => HealthCategories.Licence;

        public HealthScope Scope => HealthScope.Site;

        public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<HealthReading>>(
                [.. state.Select(s => new HealthReading(s.Key, Category, new Message("health.items.test", new Dictionary<string, object?>()), [], s.Value))]);
    }
}
