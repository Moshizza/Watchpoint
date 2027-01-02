using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Storage.Contracts;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

public sealed class CollectorTests
{
    private static readonly HealthNode _node = new(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), "node-a", ["front", "pipeline"]);
    private static readonly string _prefix = $"node.{_node.Id:N}";

    private readonly ThresholdEvaluator _evaluator = new(() => ThresholdSet.Defaults);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Collects and evaluates at each instant (seconds after T0); returns the items of the last one by id.</summary>
    private async Task<Dictionary<string, HealthItem>> RunAsync(IHealthCollector collector, params double[] seconds)
    {
        IReadOnlyList<HealthItem> items = [];
        foreach (var s in seconds.DefaultIfEmpty(0))
        {
            items = _evaluator.Evaluate(await collector.CollectAsync(At(s), Ct), At(s)).Items;
        }

        items.ShouldAllBe(i => i.Category == collector.Category);
        return items.ToDictionary(i => i.Id);
    }

    private static decimal Metric(HealthItem item, string metric) => item.Metrics.Single(m => m.Name == metric).Value;

    [Fact]
    public async Task HLT_U_001_Node_resources()
    {
        var source = new FakeNodeResources(new NodeResourceSample(90, 2L << 30, 8L << 30, 12.5, 3,
            [new VolumeSample("/data", 10L << 30, 100L << 30), new VolumeSample("/var", 4L << 30, 10L << 30)], 420));
        var items = await RunAsync(new NodeResourcesCollector(_node, source), 0, 120);

        items[$"{_prefix}.cpu"].Status.ShouldBe(HealthStatus.Warning, "90 % for two minutes");
        Metric(items[$"{_prefix}.memory"], HealthMetrics.NodeMemory).ShouldBe(25m);
        items[$"{_prefix}.memory"].Status.ShouldBe(HealthStatus.Ok);
        Metric(items[$"{_prefix}.runtime"], HealthMetrics.NodeHandles).ShouldBe(420);
        items[$"{_prefix}.disk./data"].Status.ShouldBe(HealthStatus.Warning, "10 % free (and 10 GB) is below 15 % / 20 GB");
        items[$"{_prefix}.disk./var"].Status.ShouldBe(HealthStatus.Error, "4 GB free is below 5 GB, even at 40 %");
        items[$"{_prefix}.disk./var"].Metrics.Select(m => (m.Name, m.Value, m.Unit)).ShouldBe([(HealthMetrics.NodeDiskFree, 40m, "%"), (HealthMetrics.NodeDiskFreeGb, 4m, "GB")]);

        (await new NodeResourcesCollector(_node, null).CollectAsync(T0, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task HLT_U_002_Clock_offset_against_peers()
    {
        var source = new FakeClock([new ClockOffsetSample("node-b", 0.2), new ClockOffsetSample("time.example", -1.5)]);
        var clock = (await RunAsync(new ClockCollector(_node, source), 0, 120))[$"{_prefix}.clock"];

        Metric(clock, HealthMetrics.ClockOffset).ShouldBe(1.5m);
        clock.Status.ShouldBe(HealthStatus.Warning, "1 s warning, 2 s error (CLU skew limit)");
        clock.Message!.Args["peer"].ShouldBe("time.example");
        (await new ClockCollector(_node, new FakeClock([])).CollectAsync(T0, Ct)).ShouldBeEmpty("a single node without time peers");
    }

    [Fact]
    public async Task HLT_U_121_A_system_clock_that_was_changed_is_a_warning_that_says_what_to_do_and_ends()
    {
        var source = new FakeSystemClock();
        var collector = new SystemClockCollector(_node, source);
        var key = $"{_prefix}.systemClock";
        (await RunAsync(collector, 0))[key].ShouldSatisfyAllConditions(i => i.Status.ShouldBe(HealthStatus.Ok), i => i.Message.ShouldBeNull());

        foreach (var (days, text) in new[] { (-3, "health.messages.clockBehind"), (3, "health.messages.clockAhead") })
        {
            source.Now = new SystemClockSample(T0.AddDays(days), T0);
            var item = (await RunAsync(collector, 0))[key];
            (item.Status, item.Message!.Key).ShouldBe((HealthStatus.Warning, text));
            (item.Message.Args["clock"], item.Message.Args["expected"]).ShouldBe((T0.AddDays(days), T0));
        }

        source.Now = null;
        (await RunAsync(collector, 0))[key].Status.ShouldBe(HealthStatus.Ok);
        (await new SystemClockCollector(_node, null).CollectAsync(T0, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task HLT_U_122_Two_counts_of_the_licensed_devices_that_differ_are_a_warning_of_the_node_with_both_numbers()
    {
        LicenceCountSample? now = null;
        var collector = new LicenceCountCollector(_node, new CountSource(() => now));
        var key = $"{_prefix}.licenceCount";
        (await RunAsync(collector, 0))[key].ShouldSatisfyAllConditions(i => i.Status.ShouldBe(HealthStatus.Ok), i => i.Message.ShouldBeNull());

        now = new LicenceCountSample(9.5m, 10m);
        var item = (await RunAsync(collector, 0))[key];
        (item.Status, item.Message!.Key, item.Message.Args["here"], item.Message.Args["stored"]).ShouldBe((HealthStatus.Warning, "health.messages.licenceCountsDiffer", 9.5m, 10m));
        (await new LicenceCountCollector(_node, null).CollectAsync(T0, Ct)).ShouldBeEmpty();
    }

    private sealed class CountSource(Func<LicenceCountSample?> sample) : ILicenceCountSource
    {
        public LicenceCountSample? Sample() => sample();
    }

    [Fact]
    public async Task HLT_U_003_Database()
    {
        var unreachable = await RunAsync(new DatabaseCollector(new FakeDatabase(new DatabaseSample(false, 0, 0, 0, null, 0, 0))));
        unreachable.Keys.ShouldBe(["db.reachable"]);
        unreachable["db.reachable"].Status.ShouldBe(HealthStatus.Error);

        var source = new FakeDatabase(new DatabaseSample(true, 250, 90, 100, null, 5L << 30, 3));
        var items = await RunAsync(new DatabaseCollector(source), 0, 120);
        items["db.latency"].Status.ShouldBe(HealthStatus.Error, "p95 250 ms ≥ 200 ms");
        items["db.connections"].Status.ShouldBe(HealthStatus.Warning, "90 % of the connections");
        items.ShouldNotContainKey("db.replication.lag", "no replication without HA");
        items["db.reachable"].Status.ShouldBe(HealthStatus.Ok);

        source.Sample = source.Sample with { ReplicationLagSeconds = 10, LatencyP95Ms = 10 };
        (await RunAsync(new DatabaseCollector(source), 240, 360))["db.replication.lag"].Status.ShouldBe(HealthStatus.Warning, "lag 5/30 s");
    }

    [Fact]
    public async Task HLT_U_092_A_replaced_event_log_is_shown_also_while_the_log_does_not_answer()
    {
        var sample = new EventLogSample(1, 1, 1, 100, [], 100, null, TimeSpan.FromDays(7), TimeSpan.FromSeconds(5), false);
        foreach (var source in (IEventLogHealthSource[])[new ReplacedEventLog(sample), new ReplacedEventLog(null)])
        {
            var items = await new EventLogCollector(source).CollectAsync(T0, TestContext.Current.CancellationToken);

            var item = items.Single(i => i.ItemId == "log.replaced.WP_LOG");
            item.State.ShouldBe(HealthStatus.Warning);
            item.Message!.Key.ShouldBe("health.messages.eventLogReplaced");
            item.Message.Args!["had"].ShouldBe(T0.AddHours(-1));
            item.Message.Args["now"].ShouldBe(T0);
        }
    }

    [Fact]
    public async Task HLT_U_004_Event_log()
    {
        var source = new FakeEventLog(new EventLogSample(2, 3, 95, 100, [new ConsumerLagSample("history", 20_000), new ConsumerLagSample("alarms", 10)],
            100L << 20, 1024, TimeSpan.FromHours(1), TimeSpan.FromMinutes(5), AtFloor: false));
        var items = await RunAsync(new EventLogCollector(source), 0, 120);

        items["log.cluster"].Status.ShouldBe(HealthStatus.Warning, "one NATS member down");
        items["log.storage"].Status.ShouldBe(HealthStatus.Error, "storage 95 % ≥ 90 %");
        items["log.consumer.history"].Status.ShouldBe(HealthStatus.Warning, "lag 20,000 ≥ 10,000");
        items["log.consumer.alarms"].Status.ShouldBe(HealthStatus.Ok);
        items["log.retention"].Status.ShouldBe(HealthStatus.Ok, "100 MB at 1 KB/s holds more than the one-hour retention");
    }

    [Fact]
    public async Task HLT_U_005_Pipeline()
    {
        var source = new FakePipeline(new PipelineSample(1500, 1200, 6000, 40, 2, new Dictionary<string, long> { ["commands"] = 5, ["notifications"] = 0 }));
        var items = await RunAsync(new PipelineCollector(_node, source), 0, 120);

        items[$"pipeline.{_node.Id:N}.latency"].Status.ShouldBe(HealthStatus.Error, "p95 1.2 s ≥ 1 s");
        items[$"pipeline.{_node.Id:N}.backlog"].Status.ShouldBe(HealthStatus.Warning, "backlog 6,000 ≥ 5,000");
        items[$"pipeline.{_node.Id:N}.ingest"].Metrics.Select(m => m.Name).ShouldBe([HealthMetrics.PipelineIngestRate, HealthMetrics.PipelineCoalesced, HealthMetrics.PipelineQuotaDropped]);
        items[$"pipeline.{_node.Id:N}.sideEffects"].Metrics.Select(m => (m.Name, m.Value)).ShouldBe([("pipeline.sideEffectQueue.commands", 5m), ("pipeline.sideEffectQueue.notifications", 0m)]);
    }

    [Fact]
    public async Task HLT_U_100_Records_of_devices_a_node_does_not_know_yet()
    {
        var sample = new PipelineSample(1, 1, 0, 0, null, new Dictionary<string, long>());
        var key = $"pipeline.{_node.Id:N}.aside";
        async Task<HealthItem> Item(AsideSample aside) => (await RunAsync(new PipelineCollector(_node, new FakePipeline(sample with { Aside = aside }))))[key];

        (await RunAsync(new PipelineCollector(_node, new FakePipeline(sample)))).ShouldNotContainKey(key, "a node on its own");
        (await Item(new(0, null, false))).Status.ShouldBe(HealthStatus.Ok);
        (await Item(new(3, At(0), false))).Status.ShouldBe(HealthStatus.Ok, "one query, normally");
        var late = await Item(new(3, At(0).AddSeconds(-61), false));
        (late.Status, late.Message!.Key).ShouldBe((HealthStatus.Warning, "health.messages.recordsAsideWaiting"));
        var lost = await Item(new(10_000, At(0), true));
        (lost.Status, lost.Message!.Key).ShouldBe((HealthStatus.Error, "health.messages.recordsAsideLost"));
    }

    [Fact]
    public async Task HLT_U_101_Two_servers_without_a_witness_and_removed_nodes()
    {
        (await RunAsync(new ClusterNodesCollector(null))).ShouldBeEmpty();
        (await RunAsync(new ClusterNodesCollector(new FakeCluster(null)))).ShouldBeEmpty("a node on its own");
        (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, [])))))["cluster.witness"].Status.ShouldBe(HealthStatus.Ok);

        var gone = Guid.CreateVersion7();
        var items = await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(2, [new RemovedNodeSample(gone, "node-3", At(0))]))));
        (items["cluster.witness"].Status, items["cluster.witness"].Message!.Key).ShouldBe((HealthStatus.Warning, "health.messages.clusterNoWitness"));
        (items[$"cluster.removed.{gone:N}"].Status, items[$"cluster.removed.{gone:N}"].Message!.Key).ShouldBe((HealthStatus.Warning, "health.messages.clusterRemoved"));
    }

    [Fact]
    public async Task HLT_U_105_A_pin_to_a_node_where_the_connection_cannot_run()
    {
        var id = Guid.CreateVersion7();
        var items = await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, []) { UnmetPins = [new UnmetPinSample(id, "Doors", "node-2")] })));
        var item = items[$"cluster.pin.{id:N}"];
        (item.Status, item.Message!.Key).ShouldBe((HealthStatus.Warning, "health.messages.clusterPin"));
        item.Message.Args!["node"].ShouldBe("node-2");
    }

    [Fact]
    public async Task HLT_U_102_One_copy_of_the_event_log_and_a_first_node_that_is_not_ready()
    {
        var mixed = (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, []) { MixedVersions = ["a (1.0)", "b (1.1)"] }))))["cluster.versions"];
        (mixed.Status, mixed.Message!.Key, mixed.Message.Args["nodes"]).ShouldBe((HealthStatus.Warning, "health.messages.clusterVersions", "a (1.0), b (1.1)"));
        var one = (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(1, [], Copies: 1)))))["cluster.copies"];
        (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, [])))))["cluster.versions"].Status.ShouldBe(HealthStatus.Ok);
        (one.Status, one.Message!.Key, one.Category).ShouldBe((HealthStatus.Warning, "health.messages.clusterOneCopy", HealthCategories.Security));
        var none = (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, [], 0)))))["cluster.copies"];
        (none.Status, none.Message!.Key).ShouldBe((HealthStatus.Warning, "health.messages.clusterNoCopy"), "nobody has it all now, and one copy would not be true");
        (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, [], 3)))))["cluster.copies"].Status.ShouldBe(HealthStatus.Ok);

        // The event log does not answer: nobody knows, and it is no good news.
        (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, [])))))["cluster.copies"].Status.ShouldBe(HealthStatus.Unknown);

        var self = new HealthNode(Guid.CreateVersion7(), "a", []);
        async Task<HealthItem?> First(FirstNodeSample? sample) =>
            (await RunAsync(new FirstNodeCollector(self, new FakeCluster(null) { FirstNode = sample }))).GetValueOrDefault($"cluster.firstNode.{self.Id:N}");
        (await First(null)).ShouldBeNull();
        var old = (await First(new FirstNodeSample(false, null, null, 3L << 30)))!;
        (old.Status, old.Message!.Key, old.Message.Args["size"]).ShouldBe((HealthStatus.Ok, "health.messages.clusterOldLog", 3072L));
        var failed = (await First(new FirstNodeSample(true, null, null, null)))!;
        (failed.Status, failed.Message!.Key).ShouldBe((HealthStatus.Error, "health.messages.clusterFirstNodeFailed"));
        var space = (await First(new FirstNodeSample(true, 2L << 20, 1, null)))!;
        (space.Status, space.Message!.Key, space.Message.Args["needed"], space.Message.Args["free"]).ShouldBe((HealthStatus.Error, "health.messages.clusterFirstNodeSpace", 2L, 1L));
    }

    [Fact]
    public async Task HLT_U_115_The_event_log_servers_have_no_leader()
    {
        var self = new HealthNode(Guid.CreateVersion7(), "a", []);
        async Task<HealthItem?> Of(LogLeaderSample? sample) =>
            (await RunAsync(new LogLeaderCollector(self, new FakeCluster(null) { LogLeader = sample }))).GetValueOrDefault($"log.leader.{self.Id:N}");
        (await RunAsync(new LogLeaderCollector(self, null))).ShouldBeEmpty();
        (await Of(null)).ShouldBeNull("a node on its own");
        (await Of(new LogLeaderSample(null)))!.Status.ShouldBe(HealthStatus.Ok);
        var missing = (await Of(new LogLeaderSample(At(0))))!;
        (missing.Status, missing.Message!.Key, missing.Message.Args["since"]).ShouldBe((HealthStatus.Error, "health.messages.eventLogNoLeader", At(0)));
    }

    [Fact]
    public async Task HLT_U_114_One_node_alone_has_the_event_log()
    {
        var only = (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(1, []) { OnlyLog = "node-1" }))))["cluster.witness"];
        (only.Status, only.Message!.Key, only.Message.Args["node"]).ShouldBe((HealthStatus.Warning, "health.messages.clusterOnlyLog", "node-1"));
    }

    [Fact]
    public async Task HLT_U_113_Whether_the_event_log_takes_the_records_of_this_node()
    {
        var self = new HealthNode(Guid.CreateVersion7(), "a", []);
        async Task<HealthItem?> Of(EventLogWritingSample? sample) =>
            (await RunAsync(new EventLogWritingCollector(self, new Log(sample)))).GetValueOrDefault($"log.disk.{self.Id:N}");
        (await Of(null)).ShouldBeNull();
        var good = new EventLogWritingSample(EventLogStop.None, null, true, null, null, false, 0, null, null);
        var ok = (await Of(good))!;
        (ok.Status, ok.Message).ShouldBe((HealthStatus.Ok, null));

        foreach (var (sample, status, message) in new[]
        {
            (good with { Stop = EventLogStop.DiskFull, MarginMissing = true }, HealthStatus.Error, "eventLogDiskFull"),
            (good with { Stop = EventLogStop.DiskFull, Alone = false }, HealthStatus.Error, "eventLogDiskFullOne"),
            (good with { Stop = EventLogStop.CannotWrite, Words = "input/output error" }, HealthStatus.Error, "eventLogCannotWrite"),
            (good with { Stop = EventLogStop.NotTaken, Words = "WP_LOG" }, HealthStatus.Error, "eventLogNotTaken"),
            (good with { Stop = EventLogStop.ForeignServer, Words = "WP_LOG" }, HealthStatus.Error, "eventLogForeignServer"),
            (good with { NotRecorded = 3, MarginMissing = true }, HealthStatus.Warning, "eventLogNotRecorded"),
            (good with { MarginMissing = true }, HealthStatus.Warning, "eventLogNoMargin"),
        })
        {
            var item = (await Of(sample))!;
            (item.Status, item.Message!.Key).ShouldBe((status, "health.messages." + message));
        }

        var full = (await Of(good with { Stop = EventLogStop.DiskFull, Since = At(0), FreeBytes = 5L << 20, NotRecorded = 7 }))!;
        (full.Message!.Args["free"], full.Message.Args["count"], full.Message.Args["since"]).ShouldBe((5L, 7L, At(0)));
    }

    private sealed class Log(EventLogWritingSample? writing) : IEventLogHealthSource
    {
        public EventLogWritingSample? Writing => writing;

        public ValueTask<EventLogSample?> SampleAsync(CancellationToken ct) => ValueTask.FromResult<EventLogSample?>(null);
    }

    [Fact]
    public async Task HLT_U_107_A_drained_node_says_so_and_it_is_an_error_when_nobody_else_works()
    {
        var self = new HealthNode(Guid.CreateVersion7(), "a", []);
        async Task<HealthItem?> Of(bool drained, bool alone) =>
            (await RunAsync(new DrainedNodeCollector(self, new FakeCluster(null) { IsDrained = drained, IsDrainedAlone = alone }))).GetValueOrDefault($"cluster.drained.{self.Id:N}");
        (await Of(false, false)).ShouldBeNull();
        var drained = (await Of(true, false))!;
        (drained.Status, drained.Message!.Key).ShouldBe((HealthStatus.Ok, "health.messages.clusterDrained"));
        var alone = (await Of(true, true))!;
        (alone.Status, alone.Message!.Key, alone.Message.Args["node"]).ShouldBe((HealthStatus.Error, "health.messages.clusterDrainedAlone", "a"));
    }

    [Fact]
    public async Task HLT_U_106_A_node_without_a_licence_is_a_warning_and_after_its_time_an_error()
    {
        foreach (var (until, status, message) in new[] { (At(3600), HealthStatus.Warning, "clusterStandby"), (At(-3600), HealthStatus.Error, "clusterStandbyOver") })
        {
            var node = Guid.CreateVersion7();
            var item = (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, [], 3, [new StandbyNodeSample(node, "b", until)])))))[$"cluster.standby.{node:N}"];
            (item.Status, item.Message!.Key).ShouldBe((status, "health.messages." + message));
        }
    }

    [Theory]
    [InlineData("unknown", "clusterStopUnknown")]
    [InlineData("oneServer", "clusterStopOneServer")]
    [InlineData("twoServersStops", "clusterStopTwoServersStops")]
    [InlineData("twoServersDegraded", "clusterStopTwoServersDegraded")]
    [InlineData("noMajority", "clusterStopNoMajority")]
    [InlineData("copiesIncomplete", "clusterStopCopiesIncomplete")]
    public async Task CLU_U_120_A_drained_node_that_must_not_be_stopped_yet_is_a_warning_that_says_why(string reason, string message)
    {
        var node = Guid.CreateVersion7();
        var items = await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, []) { NotToStop = [new NotToStopSample(node, "b", reason)] })));
        var item = items[$"cluster.stop.{node:N}"];
        (item.Status, item.Message!.Key, item.Message.Args["node"]).ShouldBe((HealthStatus.Warning, "health.messages." + message, "b"));
        (await RunAsync(new ClusterNodesCollector(new FakeCluster(new ClusterSample(3, []))))).Keys.ShouldNotContain(k => k.StartsWith("cluster.stop.", StringComparison.Ordinal));
    }

    private sealed class FakeCluster(ClusterSample? sample) : IClusterHealthSource
    {
        public bool IsDrained { get; init; }

        public bool IsDrainedAlone { get; init; }

        public FirstNodeSample? FirstNode { get; init; }

        public LogLeaderSample? LogLeader { get; init; }

        public ValueTask<ClusterSample?> SampleAsync(CancellationToken ct) => ValueTask.FromResult(sample);
    }

    [Fact]
    public async Task HLT_U_006_Integrations()
    {
        Guid Id(int n) => new($"00000000-0000-0000-0000-00000000000{n}");
        var source = new FakeIntegrations(
            [
                new ConnectionSample(Id(1), "Doors", IntegrationState.Faulted, At(-10), "auth_failed", false, false),
                new ConnectionSample(Id(2), "Lifts", IntegrationState.Degraded, At(-180), "slow", false, false),
                new ConnectionSample(Id(3), "Fire", IntegrationState.Reconnecting, At(-360), "timeout", false, false),
                new ConnectionSample(Id(4), "Cameras", IntegrationState.Connected, At(-3600), null, Flooding: true, Silent: false),
                new ConnectionSample(Id(5), "Meters", IntegrationState.Connected, At(-3600), null, false, false),
            ],
            [new HostSample(Id(6), "host-1", IntegrationState.Faulted, At(-5), 4), new HostSample(Id(7), "host-2", IntegrationState.Connected, At(-60), 0)]);
        var items = await RunAsync(new IntegrationsCollector(source));

        items[$"connection.{Id(1):N}"].Status.ShouldBe(HealthStatus.Error, "Faulted");
        items[$"connection.{Id(1):N}"].Message!.Args["reason"].ShouldBe("auth_failed");
        items[$"connection.{Id(2):N}"].Status.ShouldBe(HealthStatus.Ok, "degraded for 3 min only");
        items[$"connection.{Id(3):N}"].Status.ShouldBe(HealthStatus.Warning, "reconnecting for more than 5 min");
        items[$"connection.{Id(4):N}"].Status.ShouldBe(HealthStatus.Warning, "flooding");
        items[$"connection.{Id(5):N}"].Status.ShouldBe(HealthStatus.Ok);
        items[$"host.{Id(6):N}"].Status.ShouldBe(HealthStatus.Error);
        Metric(items[$"host.{Id(6):N}"], HealthMetrics.HostRestarts).ShouldBe(4);
        items[$"host.{Id(7):N}"].Status.ShouldBe(HealthStatus.Ok);
    }

    [Fact]
    public async Task HLT_U_116_A_connection_that_lost_reports_is_a_warning_for_an_hour()
    {
        var lately = Guid.NewGuid();
        var before = Guid.NewGuid();
        var down = Guid.NewGuid();
        var items = await RunAsync(new IntegrationsCollector(new FakeIntegrations(
            [
                new ConnectionSample(lately, "Doors", IntegrationState.Connected, At(-36000), null, false, false, 12, At(-3599)),
                new ConnectionSample(before, "Lifts", IntegrationState.Connected, At(-36000), null, false, false, 12, At(-3600)),
                new ConnectionSample(down, "Fire", IntegrationState.Faulted, At(-60), "timeout", false, false, 12, At(-60)),
            ],
            [])));

        items[$"connection.{lately:N}"].Status.ShouldBe(HealthStatus.Warning);
        items[$"connection.{lately:N}"].Message!.Key.ShouldBe("health.messages.connectionReportsLost");
        items[$"connection.{lately:N}"].Message!.Args["count"].ShouldBe(12L);
        items[$"connection.{before:N}"].Status.ShouldBe(HealthStatus.Ok);
        items[$"connection.{down:N}"].Status.ShouldBe(HealthStatus.Error);
        items[$"connection.{down:N}"].Message!.Key.ShouldBe("health.messages.connectionState", "a connection that is down says that first");
    }

    [Fact]
    public async Task HLT_U_117_A_silent_or_flooding_connection_is_a_warning_with_its_text_but_one_that_is_down_says_that_first()
    {
        var (silent, flooding, down) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var items = await RunAsync(new IntegrationsCollector(new FakeIntegrations(
            [
                new ConnectionSample(silent, "Doors", IntegrationState.Connected, At(-36000), null, Flooding: false, Silent: true),
                new ConnectionSample(flooding, "Lifts", IntegrationState.Connected, At(-36000), null, Flooding: true, Silent: false),
                new ConnectionSample(down, "Fire", IntegrationState.Faulted, At(-60), "timeout", Flooding: true, Silent: false),
            ],
            [])));

        (HealthStatus, string) Of(Guid id) => (items[$"connection.{id:N}"].Status, items[$"connection.{id:N}"].Message!.Key);
        Of(silent).ShouldBe((HealthStatus.Warning, "health.messages.connectionSilent"));
        Of(flooding).ShouldBe((HealthStatus.Warning, "health.messages.connectionFlooding"));
        Of(down).ShouldBe((HealthStatus.Error, "health.messages.connectionState"));
    }

    [Fact]
    public async Task HLT_U_007_Video()
    {
        var up = Guid.NewGuid();
        var down = Guid.NewGuid();
        var items = await RunAsync(new VideoCollector(new FakeVideo([new GatewaySample(up, "gw-1", true, 12, 0.5, ForcedRestarts: 2), new GatewaySample(down, "gw-2", false, 0, 0)])));

        items[$"gateway.{up:N}"].Status.ShouldBe(HealthStatus.Ok);
        Metric(items[$"gateway.{up:N}"], HealthMetrics.VideoStreams).ShouldBe(12);
        Metric(items[$"gateway.{up:N}"], HealthMetrics.VideoForcedRestarts).ShouldBe(2);
        items[$"gateway.{down:N}"].Status.ShouldBe(HealthStatus.Error, "gateway down");
        (await new VideoCollector(null).CollectAsync(T0, Ct)).ShouldBeEmpty("no VID module: no video category");
    }

    [Fact]
    public async Task HLT_U_125_Links_to_other_sites()
    {
        var (up, late, down, clock) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var items = await RunAsync(new FederationCollector(new FakeFederation(
            new FederationLinkSample(up, "Plant 1", true, T0.AddDays(-3), null, TimeSpan.FromSeconds(-29)),
            new FederationLinkSample(late, "Plant 2", false, T0.AddMinutes(-4), "fed.link.lost", null),
            new FederationLinkSample(down, "Plant 3", false, T0.AddMinutes(-6), "fed.link.unreachable", null),
            new FederationLinkSample(clock, "Plant 4", true, T0.AddDays(-3), null, TimeSpan.FromSeconds(-31)))));

        (items[$"federation.{up:N}"].Status, items[$"federation.{up:N}"].Message).ShouldBe((HealthStatus.Ok, null));
        items[$"federation.{late:N}"].Status.ShouldBe(HealthStatus.Ok, "it is dialled again");
        items[$"federation.{down:N}"].Status.ShouldBe(HealthStatus.Warning);
        items[$"federation.{down:N}"].Message!.Args!["reason"].ShouldBe("unreachable");
        items[$"federation.{clock:N}"].Status.ShouldBe(HealthStatus.Warning);
        items[$"federation.{clock:N}"].Message!.Key.ShouldBe("health.messages.federationLinkClock");
        (await new FederationCollector(null).CollectAsync(T0, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task HLT_U_008_Scripts()
    {
        (await RunAsync(new ScriptsCollector(new FakeScripts(new ScriptHostSample(true, 0, 0)))))["scripts.host"].Status.ShouldBe(HealthStatus.Ok);
        (await RunAsync(new ScriptsCollector(new FakeScripts(new ScriptHostSample(true, 2, 4)))))["scripts.host"].Status
            .ShouldBe(HealthStatus.Warning, "suspended scripts");
        (await RunAsync(new ScriptsCollector(new FakeScripts(new ScriptHostSample(false, 0, 0)))))["scripts.host"].Status.ShouldBe(HealthStatus.Error);
    }

    [Fact]
    public async Task HLT_U_091_Pdf()
    {
        (await new PdfCollector(_node, null).CollectAsync(T0, Ct)).ShouldBeEmpty();
        (await new PdfCollector(_node, new FakePdf(new PdfSample(false, null))).CollectAsync(T0, Ct)).ShouldBeEmpty("PDF is optional");
        foreach (var (problem, text) in new[] { ((string?)null, (string?)null), ("sandbox", "health.messages.pdfSandbox"), ("not_started", "health.messages.pdfNotStarted") })
        {
            var item = (await new PdfCollector(_node, new FakePdf(new PdfSample(true, problem))).CollectAsync(T0, Ct)).ShouldHaveSingleItem();
            (item.ItemId, item.Category, item.Message?.Key).ShouldBe(($"node.{_node.Id:N}.pdf", HealthCategories.Node, text));
            item.State.ShouldBe(problem is null ? HealthStatus.Ok : HealthStatus.Warning);
        }
    }

    [Fact]
    public async Task HLT_U_120_Export_folders_of_reports()
    {
        (await new ExportFolderCollector(_node, null).CollectAsync(T0, Ct)).ShouldBeEmpty();
        var texts = new Dictionary<string, string?>
        {
            ["good"] = null, ["folder_not_allowed"] = "exportNotInSettings", ["folder_missing"] = "exportMissing", ["not_writable"] = "exportNotWritable",
            ["full"] = "exportFull", ["too_slow"] = "exportSlow", ["failed"] = "exportFailed",
        };
        var items = await new ExportFolderCollector(_node, new FakeExportFolders([.. texts.Select(t => new ExportFolderSample(t.Key, t.Value is null ? null : t.Key))])).CollectAsync(T0, Ct);
        items.Select(i => (i.ItemId, i.State, i.Message?.Key)).ShouldBe(texts.Select(t =>
            ($"node.{_node.Id:N}.export.{t.Key}", (HealthStatus?)(t.Value is null ? HealthStatus.Ok : HealthStatus.Warning), t.Value is null ? null : "health.messages." + t.Value)));
    }

    [Fact]
    public async Task HLT_U_009_Files()
    {
        var source = new FakeFiles(new FilesSample([new FileCategorySample("recordings", 96, 100), new FileCategorySample("exports", 10, null)], 1, 7));
        var items = await RunAsync(new FilesCollector(source), 0, 120);

        items["files.recordings"].Status.ShouldBe(HealthStatus.Error, "quota 96 % ≥ 95 %");
        items["files.exports"].Metrics.ShouldHaveSingleItem().Name.ShouldBe(HealthMetrics.FilesUsageBytes);
        items["files.integrity"].Status.ShouldBe(HealthStatus.Error, "an integrity issue is an immediate error");
    }

    [Fact]
    public async Task HLT_U_108_File_copies_of_this_node()
    {
        var sample = new FilesSample([], 0, 0);
        (await new FileCopiesCollector(_node, new FakeFiles(sample)).CollectAsync(T0, Ct)).ShouldBeEmpty("a single node makes no copies");
        foreach (var problem in new[] { null, "fileCopiesDiskFull" })
        {
            var item = (await new FileCopiesCollector(_node, new FakeFiles(sample) { Copies = new FileCopiesSample(problem) }).CollectAsync(T0, Ct)).ShouldHaveSingleItem();
            (item.ItemId, item.Category).ShouldBe(($"node.{_node.Id:N}.fileCopies", HealthCategories.Files));
            (item.State, item.Message?.Key).ShouldBe(problem is null ? (HealthStatus.Ok, null) : (HealthStatus.Warning, "health.messages.fileCopiesDiskFull"));
        }
    }

    [Fact]
    public async Task HLT_U_110_Files_that_are_alone_large_unknown_or_deleted_and_still_there()
    {
        var sample = new FilesSample([], 0, 0);
        (await new FilesCollector(new FakeFiles(sample)).CollectAsync(T0, Ct)).ShouldHaveSingleItem().ItemId.ShouldBe("files.integrity");
        var (away, removed) = (Guid.NewGuid(), Guid.NewGuid());
        var items = (await new FilesCollector(new FakeFiles(sample with
        {
            CopiesAlone = 2,
            CopiesLeftOut = 3,
            Unknown = 4,
            UnknownUntil = T0.AddDays(7),
            OpenPurges = [new OpenPurgesSample(away, "b", 5, Removed: false), new OpenPurgesSample(removed, "c", 6, Removed: true)],
        })).CollectAsync(T0, Ct)).ToDictionary(i => i.ItemId, i => (i.State, i.Message?.Key));

        items["files.alone"].ShouldBe((HealthStatus.Warning, "health.messages.filesAlone"));
        items["files.large"].ShouldBe((HealthStatus.Ok, "health.messages.filesLarge"));
        items["files.unknown"].ShouldBe((HealthStatus.Warning, "health.messages.filesUnknown"));
        items[$"files.purges.{away:N}"].ShouldBe((HealthStatus.Ok, "health.messages.filesPurgesWait"));
        items[$"files.purges.{removed:N}"].ShouldBe((HealthStatus.Warning, "health.messages.filesPurgesRemoved"));

        var good = await new FilesCollector(new FakeFiles(sample with { CopiesAlone = 0 })).CollectAsync(T0, Ct);
        good.Single(i => i.ItemId == "files.alone").State.ShouldBe(HealthStatus.Ok);
    }

    [Fact]
    public async Task HLT_U_010_Security()
    {
        var source = new FakeSecurity(new SecuritySample(
            [new CertificateSample("node", "CN=node-a", At(0).AddDays(20)), new CertificateSample("ca", "CN=Site CA", At(0).AddDays(3)),
             new CertificateSample("smtp", "CN=mail", At(0).AddDays(400))],
            AuditChainValid: false, FailedSignInsPerHour: 12));
        var items = await RunAsync(new SecurityCollector(_node, source));

        items["certificate.node"].Status.ShouldBe(HealthStatus.Warning, "expires in 20 days (< 30)");
        items["certificate.ca"].Status.ShouldBe(HealthStatus.Error, "expires in 3 days (< 7)");
        items["certificate.smtp"].Status.ShouldBe(HealthStatus.Ok);
        items["security.audit"].Status.ShouldBe(HealthStatus.Error, "chain verification failed");
        Metric(items[$"security.signIns.{_node.Id:N}"], HealthMetrics.FailedSignIns).ShouldBe(12);

        source.Sample = source.Sample with { AuditChainValid = null };
        (await RunAsync(new SecurityCollector(_node, source)))["security.audit"].Status.ShouldBe(HealthStatus.Unknown, "no verification ran yet");
    }

    [Fact]
    public async Task HLT_U_070_An_event_log_that_does_not_answer_or_is_not_measured_yet_is_unknown()
    {
        var silent = await RunAsync(new EventLogCollector(new SilentEventLog()));
        silent.Keys.Order().ShouldBe(["log.cluster", "log.positions", "log.retention", "log.storage"]);
        silent.Values.ShouldAllBe(i => i.Status == HealthStatus.Unknown);

        var items = await RunAsync(new EventLogCollector(new FakeEventLog(new EventLogSample(1, 1, 95, null, [],
            100L << 20, null, TimeSpan.FromHours(1), TimeSpan.FromMinutes(5), AtFloor: false))));
        items["log.storage"].Status.ShouldBe(HealthStatus.Unknown, "no limit is known");
        items["log.retention"].Status.ShouldBe(HealthStatus.Unknown, "the ingest rate is not measured yet");
        items["log.cluster"].Status.ShouldBe(HealthStatus.Ok);
    }

    [Fact]
    public async Task HLT_U_071_Own_certificates_and_refused_sign_ins_are_node_items_and_an_unread_certificate_is_unknown()
    {
        var source = new FakeSecurity(new SecuritySample(
            [new CertificateSample("node", "CN=node-a", At(0).AddDays(60), OfNode: true), new CertificateSample("ca", "?", null)],
            AuditChainValid: true, FailedSignInsPerHour: 3));
        var readings = await new SecurityCollector(_node, source).CollectAsync(At(0), Ct);
        var scopes = readings.ToDictionary(r => r.ItemId, r => r.Scope);

        scopes[$"certificate.node.{_node.Id:N}"].ShouldBe(HealthScope.Node);
        scopes[$"security.signIns.{_node.Id:N}"].ShouldBe(HealthScope.Node);
        scopes["certificate.ca"].ShouldBeNull("the scope of the collector, Site");
        scopes["security.audit"].ShouldBeNull();
        (await RunAsync(new SecurityCollector(_node, source)))["certificate.ca"].Status.ShouldBe(HealthStatus.Unknown);

        source.Sample = source.Sample with { FailedSignInsPerHour = null };
        (await new SecurityCollector(_node, source).CollectAsync(At(0), Ct)).ShouldNotContain(r => r.ItemId.StartsWith("security.signIns"));
    }

    [Fact]
    public async Task HLT_U_094_Audit_records_that_wait_or_are_lost_show_on_the_node_that_has_them()
    {
        var source = new FakeSecurity(new SecuritySample([], AuditChainValid: true, FailedSignInsPerHour: null));
        (await new SecurityCollector(_node, source).CollectAsync(At(0), Ct)).ShouldNotContain(r => r.ItemId.StartsWith("security.auditBacklog"));

        async Task<(HealthStatus Status, string? Message)> Run(AuditBacklogSample sample)
        {
            source.Sample = source.Sample with { AuditBacklog = sample };
            var reading = (await new SecurityCollector(_node, source).CollectAsync(At(0), Ct)).Single(r => r.ItemId == $"security.auditBacklog.{_node.Id:N}");
            reading.Scope.ShouldBe(HealthScope.Node);
            return (reading.State!.Value, reading.Message?.Key);
        }

        (await Run(new(0, null, 0, 0))).ShouldBe((HealthStatus.Ok, null));
        (await Run(new(40, At(0).AddSeconds(-59), 0, 0))).ShouldBe((HealthStatus.Ok, null), "a full second or two is normal");
        (await Run(new(40, At(0).AddSeconds(-60), 3, 0))).ShouldBe((HealthStatus.Warning, "health.messages.auditWaiting"));
        (await Run(new(0, null, 3, 0))).ShouldBe((HealthStatus.Warning, "health.messages.auditInFiles"));
        (await Run(new(0, null, 3, 1))).ShouldBe((HealthStatus.Error, "health.messages.auditLost"));
    }

    [Fact]
    public async Task HLT_U_011_Licence()
    {
        async Task<HealthItem> Run(LicenceSample sample) => (await RunAsync(new LicenceCollector(new FakeLicence(sample))))["licence"];

        var valid = await Run(new LicenceSample(LicenceHealthState.Valid, null, [new QuotaUsageSample("devices", 450, 500)]));
        valid.Status.ShouldBe(HealthStatus.Ok);
        valid.Metrics.ShouldHaveSingleItem().ShouldBe(new HealthMetric("licence.usage.devices", 90m, "%", null, null));
        (await Run(new LicenceSample(LicenceHealthState.Grace, At(0).AddDays(10), []))).Status.ShouldBe(HealthStatus.Warning);
        (await Run(new LicenceSample(LicenceHealthState.Unknown, At(0).AddDays(10), []))).Status.ShouldBe(HealthStatus.Warning);
        var ending = await Run(new LicenceSample(LicenceHealthState.TermEnding, At(0).AddDays(10), []));
        (ending.Status, ending.Message!.Key).ShouldBe((HealthStatus.Warning, "health.messages.licenceTermEnding"));
        var announced = await Run(new LicenceSample(LicenceHealthState.TermAnnounced, At(0).AddDays(20), []));
        (announced.Status, announced.Message!.Key).ShouldBe((HealthStatus.Ok, "health.messages.licenceTermEnding"));
        (await Run(new LicenceSample(LicenceHealthState.Restricted, null, []))).Status.ShouldBe(HealthStatus.Error);
    }

    [Fact]
    public async Task HLT_U_012_Backups()
    {
        var source = new FakeBackups(new BackupSample(At(0).AddHours(-30), 1L << 30));
        (await RunAsync(new BackupsCollector(source)))["backups.last"].Status.ShouldBe(HealthStatus.Warning, "30 h > 26 h");
        source.Sample = new BackupSample(At(0).AddHours(-80), null);
        (await RunAsync(new BackupsCollector(source)))["backups.last"].Status.ShouldBe(HealthStatus.Error, "80 h > 72 h");
        source.Sample = new BackupSample(null, null);
        (await RunAsync(new BackupsCollector(source)))["backups.last"].Status.ShouldBe(HealthStatus.Error, "never backed up");
    }

    [Fact]
    public async Task HLT_U_097_Alarm_messages_that_reached_nobody()
    {
        var source = new FakeNotifications();
        (await RunAsync(new NotificationsCollector(source)))["notifications.unreached"].Status.ShouldBe(HealthStatus.Ok);
        source.Sample = new NotificationSample(3, At(0).AddHours(-2), []);
        var item = (await RunAsync(new NotificationsCollector(source)))["notifications.unreached"];
        item.Status.ShouldBe(HealthStatus.Warning);
        item.Message!.Key.ShouldBe("health.messages.notificationsUnreached");
        item.Message.Args.ShouldBe(new Dictionary<string, object?> { ["count"] = 3, ["latest"] = At(0).AddHours(-2) }, ignoreOrder: true);
    }

    [Fact]
    public async Task HLT_U_099_A_roster_whose_fallback_reaches_nobody()
    {
        var source = new FakeNotifications();
        (await RunAsync(new NotificationsCollector(source)))["notifications.rosters"].Status.ShouldBe(HealthStatus.Ok);
        source.Sample = new NotificationSample(0, null, ["Guards", "Night"]);
        var item = (await RunAsync(new NotificationsCollector(source)))["notifications.rosters"];
        item.Status.ShouldBe(HealthStatus.Error);
        item.Message!.Key.ShouldBe("health.messages.rosterWithoutFallback");
        item.Message.Args["rosters"].ShouldBe("Guards, Night");
    }

    [Fact]
    public async Task HLT_U_103_A_quota_that_stops_or_delays_messages()
    {
        var source = new FakeNotifications();
        async Task<(HealthStatus, string?, object?)> ItemAsync(string arg, NotificationQuotaSample? quotas)
        {
            source.Sample = new NotificationSample(0, null, [], quotas);
            var item = (await RunAsync(new NotificationsCollector(source)))["notifications.quotas"];
            return (item.Status, item.Message?.Key, item.Message?.Args[arg]);
        }

        (await ItemAsync("count", null)).ShouldBe((HealthStatus.Ok, null, null));
        (await ItemAsync("count", new(0, 0, []))).ShouldBe((HealthStatus.Ok, null, null));
        (await ItemAsync("count", new(7, 0, []))).ShouldBe((HealthStatus.Warning, "health.messages.notificationsQuotaWaiting", 7));
        (await ItemAsync("channels", new(7, 0, ["sms", "sms-2"]))).ShouldBe((HealthStatus.Warning, "health.messages.notificationsQuotaExceeded", "sms, sms-2"));
        (await ItemAsync("count", new(7, 2, ["sms"]))).ShouldBe((HealthStatus.Error, "health.messages.notificationsQuotaRefused", 2));
    }

    [Fact]
    public async Task HLT_U_104_The_modems_that_send_SMS()
    {
        var source = new FakeNotifications
        {
            Sample = new NotificationSample(0, null, [], null, [new("a", "ready", 64), new("b", "ready", 19), new("c", "pinRefused", null), new("d", "ready", null)]),
        };
        var items = await RunAsync(new NotificationsCollector(source));
        (HealthStatus?, string?) Of(string id) => (items["notifications.modem." + id].Status, items["notifications.modem." + id].Message?.Key);
        Of("a").ShouldBe((HealthStatus.Ok, null));
        Of("b").ShouldBe((HealthStatus.Warning, "health.messages.notificationsModemWeak"));
        Of("c").ShouldBe((HealthStatus.Error, "health.messages.notificationsModem"));
        Of("d").ShouldBe((HealthStatus.Ok, null), "the signal is not known");
        items["notifications.modem.c"].Message!.Args["status"].ShouldBe("pinRefused");
    }

    [Fact]
    public async Task HLT_U_098_The_reader_of_alarm_records_is_behind()
    {
        var source = new FakeNotifier();
        (await new AlarmNotifierCollector(source).CollectAsync(At(0), Ct)).ShouldBeEmpty("another node reads");
        source.Behind = TimeSpan.FromSeconds(60);
        (await RunAsync(new AlarmNotifierCollector(source)))["notifications.alarms"].Status.ShouldBe(HealthStatus.Ok);
        source.Behind = TimeSpan.FromSeconds(61);
        var item = (await RunAsync(new AlarmNotifierCollector(source)))["notifications.alarms"];
        item.Status.ShouldBe(HealthStatus.Warning);
        item.Message!.Key.ShouldBe("health.messages.notificationsLate");
    }

    private sealed class FakeNotifier : IAlarmNotifierHealthSource
    {
        public TimeSpan? Behind { get; set; }
    }

    [Fact]
    public async Task HLT_U_045_Objects_whose_calendar_does_not_exist()
    {
        var source = new FakeCalendarFaults(new CalendarFaultsSample([], 0, 0));
        (await RunAsync(new ConfigurationCollector(ThisNode, source, null)))["configuration.calendars"].Status.ShouldBe(HealthStatus.Ok);
        source.Sample = new CalendarFaultsSample(["night", "office"], 2, 1);
        var item = (await RunAsync(new ConfigurationCollector(ThisNode, source, null)))["configuration.calendars"];
        item.Status.ShouldBe(HealthStatus.Error);
        item.Message!.Key.ShouldBe("health.messages.calendarMissing");
        item.Message.Args.ShouldBe(new Dictionary<string, object?> { ["calendars"] = "night, office", ["rules"] = 2, ["grants"] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task HLT_U_095_Automations_that_do_not_do_what_they_should()
    {
        var source = new FakeAutomations();
        async Task<(HealthStatus?, string?)> ItemAsync() => (await RunAsync(new AutomationsCollector(source)))["configuration.automations"] is var i ? (i.Status, i.Message?.Key) : default;
        (await ItemAsync()).ShouldBe((HealthStatus.Ok, null));
        source.Now = new AutomationFaultsSample(0, 2);
        (await ItemAsync()).ShouldBe((HealthStatus.Warning, "health.messages.automationsNotFirst"));
        source.Now = new AutomationFaultsSample(1, 2);
        (await ItemAsync()).ShouldBe((HealthStatus.Error, "health.messages.automationsCannotRun"));
        (await new AutomationsCollector(null).CollectAsync(DateTimeOffset.UnixEpoch, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task HLT_U_096_A_node_that_cannot_read_what_another_one_changed()
    {
        var revisions = new FakeRevisions();
        (await RunAsync(new ConfigurationCollector(ThisNode, null, revisions))).ShouldBeEmpty("a node on its own");

        revisions.HasOtherNodes = true;
        var key = $"configuration.current.{ThisNode.Id:N}";
        (await RunAsync(new ConfigurationCollector(ThisNode, null, revisions)))[key].Status.ShouldBe(HealthStatus.Ok);
        revisions.Behind = ["Alarms", "Scheduling"];
        var item = (await RunAsync(new ConfigurationCollector(ThisNode, null, revisions)))[key];
        item.Status.ShouldBe(HealthStatus.Error);
        item.Message!.Key.ShouldBe("health.messages.configurationBehind");
        item.Message.Args.ShouldBe(new Dictionary<string, object?> { ["parts"] = 2 });
    }

    [Fact]
    public async Task HLT_U_119_A_node_whose_database_belongs_to_another_site_says_both_ids()
    {
        var site = new FakeSite();
        (await RunAsync(new ConfigurationCollector(ThisNode, null, null, site))).ShouldBeEmpty("the site is the right one");

        var (database, node) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        site.Other = new OtherSiteSample(database, node);
        var item = (await RunAsync(new ConfigurationCollector(ThisNode, null, null, site)))[$"configuration.site.{ThisNode.Id:N}"];
        item.Status.ShouldBe(HealthStatus.Error);
        item.Message!.Key.ShouldBe("health.messages.configurationOtherSite");
        item.Message.Args.ShouldBe(new Dictionary<string, object?> { ["database"] = database.ToString("D"), ["node"] = node.ToString("D") });
    }

    [Fact]
    public void HLT_U_031_Effective_log_retention_is_reserved_bytes_over_ingest_rate()
    {
        EventLogSample Sample(double bytesPerSecond, bool floor = false) =>
            new(3, 3, 0, 100, [], 100L << 20, bytesPerSecond, TimeSpan.FromHours(24), TimeSpan.FromMinutes(5), floor);

        var ok = EventLogCollector.EffectiveRetention(Sample(1024));
        ok.Metrics.ShouldHaveSingleItem().ShouldBe(new MetricReading(HealthMetrics.LogEffectiveRetention, 102_400m, "s", Warning: 86_400m, Error: 600m));

        HealthStatus Evaluate(EventLogSample sample) => new ThresholdEvaluator(() => ThresholdSet.Defaults)
            .Evaluate([EventLogCollector.EffectiveRetention(sample)], T0).Items.Single().Status;
        Evaluate(Sample(1024)).ShouldBe(HealthStatus.Ok, "28 h of log ≥ 24 h retention");
        Evaluate(Sample(10 * 1024)).ShouldBe(HealthStatus.Warning, "2.8 h < Log:Retention 24 h");
        Evaluate(Sample(1024 * 1024)).ShouldBe(HealthStatus.Error, "100 s < 2 × snapshot interval (600 s)");
        Evaluate(Sample(0)).ShouldBe(HealthStatus.Ok, "no ingest: the configured retention");
        Evaluate(Sample(1024, floor: true)).ShouldBe(HealthStatus.Warning, "stream at its 64 MB floor: readiness degraded");
        EventLogCollector.EffectiveRetention(Sample(1024, floor: true)).Message!.Key.ShouldBe("health.messages.eventLogAtFloor");
    }

    private sealed class FakeSite : ISiteHealthSource
    {
        public OtherSiteSample? Other { get; set; }

        public OtherSiteSample? Sample() => Other;
    }

    private sealed class FakeNodeResources(NodeResourceSample sample) : INodeResourceSource
    {
        public NodeResourceSample Sample() => sample;
    }

    private sealed class FakeSystemClock : ISystemClockSource
    {
        public SystemClockSample? Now { get; set; }

        public SystemClockSample? Sample() => Now;
    }

    private sealed class FakeClock(IReadOnlyList<ClockOffsetSample> offsets) : IClockOffsetSource
    {
        public ValueTask<IReadOnlyList<ClockOffsetSample>> OffsetsAsync(CancellationToken ct) => ValueTask.FromResult(offsets);
    }

    private sealed class FakeDatabase(DatabaseSample sample) : IDatabaseHealthSource
    {
        public DatabaseSample Sample { get; set; } = sample;

        public ValueTask<DatabaseSample> SampleAsync(CancellationToken ct) => ValueTask.FromResult(Sample);
    }

    private sealed class FakeEventLog(EventLogSample sample) : IEventLogHealthSource
    {
        public ValueTask<EventLogSample?> SampleAsync(CancellationToken ct) => ValueTask.FromResult<EventLogSample?>(sample);
    }

    private sealed class ReplacedEventLog(EventLogSample? sample) : IEventLogHealthSource
    {
        public IReadOnlyList<ReplacedStreamSample> Replaced => [new("WP_LOG", 1, T0.AddHours(-1), T0)];

        public ValueTask<EventLogSample?> SampleAsync(CancellationToken ct) => ValueTask.FromResult(sample);
    }

    private sealed class SilentEventLog : IEventLogHealthSource
    {
        public ValueTask<EventLogSample?> SampleAsync(CancellationToken ct) => ValueTask.FromResult<EventLogSample?>(null);
    }

    private sealed class FakePipeline(PipelineSample sample) : IPipelineHealthSource
    {
        public PipelineSample Sample() => sample;
    }

    private sealed class FakeIntegrations(IReadOnlyList<ConnectionSample> connections, IReadOnlyList<HostSample> hosts) : IIntegrationHealthSource
    {
        public IReadOnlyList<ConnectionSample> Connections() => connections;

        public IReadOnlyList<HostSample> Hosts() => hosts;
    }

    private sealed class FakeVideo(IReadOnlyList<GatewaySample> gateways) : IVideoHealthSource
    {
        public ValueTask<IReadOnlyList<GatewaySample>> GatewaysAsync(CancellationToken ct) => ValueTask.FromResult(gateways);
    }

    private sealed class FakeFederation(params FederationLinkSample[] links) : IFederationHealthSource
    {
        public ValueTask<IReadOnlyList<FederationLinkSample>> LinksAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<FederationLinkSample>>(links);
    }

    private sealed class FakeScripts(ScriptHostSample sample) : IScriptHostHealthSource
    {
        public ScriptHostSample Sample() => sample;
    }

    private sealed class FakePdf(PdfSample sample) : IPdfHealthSource
    {
        public PdfSample Sample() => sample;
    }

    private sealed class FakeExportFolders(IReadOnlyList<ExportFolderSample> samples) : IExportFolderHealthSource
    {
        public IReadOnlyList<ExportFolderSample> Sample() => samples;
    }

    private sealed class FakeFiles(FilesSample sample) : IFilesHealthSource
    {
        public FileCopiesSample? Copies { get; init; }

        public ValueTask<FilesSample> SampleAsync(CancellationToken ct) => ValueTask.FromResult(sample);
    }

    private sealed class FakeSecurity(SecuritySample sample) : ISecurityHealthSource
    {
        public SecuritySample Sample { get; set; } = sample;

        public ValueTask<SecuritySample> SampleAsync(CancellationToken ct) => ValueTask.FromResult(Sample);
    }

    private sealed class FakeLicence(LicenceSample sample) : ILicenceHealthSource
    {
        public LicenceSample Sample() => sample;
    }

    private sealed class FakeAutomations : IAutomationHealthSource
    {
        public AutomationFaultsSample Now { get; set; } = new(0, 0);

        public AutomationFaultsSample Sample() => Now;
    }

    private static HealthNode ThisNode { get; } = new(Guid.Parse("0f000000-0000-0000-0000-000000000001"), "node-a", []);

    private sealed class FakeRevisions : IConfigurationRevisions
    {
        public bool HasOtherNodes { get; set; }

        public IReadOnlyList<string> Behind { get; set; } = [];

        public void Start()
        {
        }

        public Task<IPublishRevisions> CatchUpAsync(IReadOnlyCollection<string> parts, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeNotifications : INotificationHealthSource
    {
        public NotificationSample Sample { get; set; } = new(0, null, []);

        public ValueTask<NotificationSample> SampleAsync(DateTimeOffset since, CancellationToken ct) => ValueTask.FromResult(Sample);
    }

    private sealed class FakeCalendarFaults(CalendarFaultsSample sample) : ICalendarHealthSource
    {
        public CalendarFaultsSample Sample { get; set; } = sample;

        public ValueTask<CalendarFaultsSample> SampleAsync(CancellationToken ct) => ValueTask.FromResult(Sample);
    }

    private sealed class FakeBackups(BackupSample sample) : IBackupHealthSource
    {
        public BackupSample Sample { get; set; } = sample;

        public ValueTask<BackupSample> SampleAsync(CancellationToken ct) => ValueTask.FromResult(Sample);
    }
}
