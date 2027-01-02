using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

/// <summary>One node of a cluster raises the events of the site-wide items (spec HLT §6, T9.05e).</summary>
public sealed class SiteHealthReportTests : IDisposable
{
    private readonly Site _site = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _site.Dispose();

    [Fact]
    public async Task HLT_U_037_A_site_wide_item_raises_its_event_once_and_a_node_item_on_its_own_node()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);

        _site.Licence = HealthStatus.Error;
        a.Cpu = 99;
        b.Cpu = 99;
        await _site.TicksAsync(40, 200, Ct);
        _site.Licence = HealthStatus.Ok;
        await _site.TicksAsync(210, 230, Ct);

        _site.Log.Of("licence").ShouldBe(["health.error", "health.recovered"]);
        _site.Log.Of("node.a.cpu").ShouldBe(["health.error"]);
        _site.Log.Of("node.b.cpu").ShouldBe(["health.error"]);
        a.Logs.WithEventId(3708).Count().ShouldBe(1);
        b.Logs.WithEventId(3708).ShouldBeEmpty();
    }

    [Fact]
    public async Task HLT_U_038_The_next_node_repeats_no_event_and_reports_what_changed_in_between()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);
        _site.Licence = HealthStatus.Warning;
        await _site.TicksAsync(40, 60, Ct);
        _site.Log.All.ShouldBe([("health.warning", "licence")]);

        // A dies. Before its lease expires a fault comes and goes, and another one stays.
        a.Alive = false;
        _site.Database = HealthStatus.Error;
        await _site.TicksAsync(70, 70, Ct);
        _site.Database = HealthStatus.Ok;
        _site.Backups = HealthStatus.Error;
        await _site.TicksAsync(80, 80, Ct);
        _site.Log.All.Count.ShouldBe(1, "nobody holds the lease");
        _site.Grant(b);
        await _site.TicksAsync(90, 110, Ct);

        _site.Log.All.ShouldBe([("health.warning", "licence"), ("health.error", "db"), ("health.recovered", "db"), ("health.error", "backups")]);
        _site.Licence = HealthStatus.Ok;
        await _site.TicksAsync(120, 130, Ct);
        _site.Log.All[^1].ShouldBe(("health.recovered", "licence"), "B recovers what A reported");
        _site.Log.All.Count.ShouldBe(5);
        _site.Log.PayloadOf(4)["from"].AsString().ShouldBe("warning");
    }

    [Fact]
    public async Task HLT_U_038_A_node_that_loses_the_lease_and_gets_it_back_continues_from_the_other_nodes_report()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);

        // Between two snapshots of A the lease goes to B and back: B reported the fault meanwhile.
        _site.Grant(b);
        _site.Licence = HealthStatus.Error;
        await b.TickAsync(40, Ct);
        _site.Grant(a);
        await _site.TicksAsync(50, 70, Ct);

        _site.Log.All.ShouldBe([("health.error", "licence")]);
        a.Logs.WithEventId(3709).Count().ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HLT_U_039_An_event_in_flight_when_the_node_dies_is_published_again_under_the_same_id(bool stored)
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);

        // A sends its snapshot, then dies while it publishes: the log may have stored the event or not.
        _site.Log.StoresThenFails = stored;
        _site.Log.Unavailable = !stored;
        _site.Licence = HealthStatus.Error;
        await a.TickAsync(40, Ct);
        a.Alive = false;
        _site.Log.StoresThenFails = false;
        _site.Log.Unavailable = false;

        // It is over before B measures: B alone would never know of it.
        _site.Licence = HealthStatus.Ok;
        _site.Grant(b);
        await _site.TicksAsync(50, 70, Ct);

        _site.Log.All.ShouldBe([("health.error", "licence"), ("health.recovered", "licence")]);
        _site.Log.Duplicates.ShouldBe(stored ? 1 : 0);
    }

    [Fact]
    public async Task HLT_U_039_The_next_node_gives_an_event_it_saw_itself_the_id_of_the_former_node()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);

        // The log stores A's event, but the snapshot that announced it is lost and A dies.
        _site.Licence = HealthStatus.Error;
        _site.SnapshotsLost = true;
        await a.TickAsync(40, Ct);
        a.Alive = false;
        _site.SnapshotsLost = false;
        _site.Grant(b);
        await _site.TicksAsync(50, 70, Ct);

        _site.Log.All.ShouldBe([("health.error", "licence")]);
        _site.Log.Duplicates.ShouldBe(1);
    }

    [Fact]
    public async Task HLT_U_039_Site_events_wait_in_order_while_the_event_log_is_unavailable()
    {
        var a = _site.Node("a");
        _site.Grant(a);
        _site.Log.Unavailable = true;
        _site.Licence = HealthStatus.Error;
        await _site.TicksAsync(0, 10, Ct);
        _site.Licence = HealthStatus.Ok;
        _site.Database = HealthStatus.Error;
        await _site.TicksAsync(20, 20, Ct);
        a.Logs.WithEventId(3707).Count().ShouldBe(1, "one line per outage");

        _site.Log.Unavailable = false;
        await _site.TicksAsync(30, 40, Ct);

        _site.Log.All.ShouldBe([("health.error", "licence"), ("health.error", "db"), ("health.recovered", "licence")], ignoreOrder: true);
        _site.Log.Of("licence").ShouldBe(["health.error", "health.recovered"]);
    }

    [Fact]
    public async Task HLT_U_040_A_node_that_has_just_started_takes_over_without_a_false_recovery()
    {
        var a = _site.Node("a");
        _site.Grant(a);
        _site.Latency = 500;
        await _site.TicksAsync(0, 130, Ct);
        _site.Log.All.ShouldBe([("health.error", "db.latency")]);

        // B starts, hears A once, and A dies: B has not seen the latency long enough to call it an error itself.
        var b = _site.Node("b");
        await _site.TicksAsync(140, 140, Ct);
        a.Alive = false;
        _site.Grant(b);
        await _site.TicksAsync(150, 300, Ct);
        _site.Log.All.Count.ShouldBe(1, "still the same error");

        _site.Latency = 5;
        await _site.TicksAsync(310, 440, Ct);
        _site.Log.Of("db.latency").ShouldBe(["health.error", "health.recovered"]);
    }

    [Fact]
    public async Task HLT_U_040_A_node_that_knows_no_report_listens_first_and_every_node_passes_the_report_on()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        _site.Licence = HealthStatus.Error;
        await _site.TicksAsync(0, 40, Ct);
        _site.Log.All.Count.ShouldBe(1);

        // A dies; C starts and gets the lease at once. It never heard A, but B did.
        a.Alive = false;
        var c = _site.Node("c");
        _site.Grant(c);
        await c.TickAsync(50, Ct);
        await b.TickAsync(51, Ct);
        await c.TickAsync(60, Ct);
        await _site.TicksAsync(70, 90, Ct);
        _site.Log.All.Count.ShouldBe(1, "C knows from B that the error was reported");

        // Nobody knows a report: the first node waits, then starts one.
        using var fresh = new Site { Licence = HealthStatus.Error };
        var d = fresh.Node("d");
        fresh.Node("e");
        fresh.Grant(d);
        await fresh.TicksAsync(0, 10, Ct);
        fresh.Log.All.ShouldBeEmpty();
        await fresh.TicksAsync(20, 30, Ct);
        fresh.Log.All.ShouldBe([("health.error", "licence")]);
    }

    [Fact]
    public async Task HLT_U_041_The_report_survives_the_snapshot_channel_and_the_site_wide_collectors_are_known()
    {
        var a = _site.Node("a");
        _site.Grant(a);
        _site.Log.Unavailable = true;
        _site.Licence = HealthStatus.Error;
        _site.Latency = 500;
        a.Integrations.Connection = IntegrationState.Faulted;
        await _site.TicksAsync(0, 130, Ct);
        var sent = a.Sent.ShouldNotBeNull();
        sent.SiteReport.ShouldNotBeNull().Pending.Count.ShouldBe(3);

        var snapshot = JsonSerializer.Deserialize<NodeHealthSnapshot>(JsonSerializer.SerializeToUtf8Bytes(sent, HealthJson.Options), HealthJson.Options)!;
        snapshot.Roaming.ShouldBe([new RoamingHealthLevel(Integrations.ConnectionItem, ThresholdEvaluator.StateMetric, HealthStatus.Error, 0, null, null)]);
        var received = snapshot.SiteReport.ShouldNotBeNull();
        received.Levels.Where(l => l.Roaming).Select(l => l.ItemId).ShouldBe([Integrations.ConnectionItem]);
        received.Levels.ShouldBe(sent.SiteReport.Levels);
        received.Pending.ShouldBe(sent.SiteReport.Pending);
        (received.Chain, received.Revision, received.At).ShouldBe((sent.SiteReport.Chain, sent.SiteReport.Revision, sent.SiteReport.At));

        var services = new ServiceCollection();
        services.AddSingleton<IHealthEnvironment>(new Environment());
        services.AddWatchpointHealth(Path.GetTempPath());
        services.Remove(services.Single(s => s.ServiceType == typeof(IDatabaseHealthSource)));
        await using var provider = services.BuildServiceProvider();
        provider.GetServices<IHealthCollector>().Where(c => c.Scope == HealthScope.Site).Select(c => c.Name).Order(StringComparer.Ordinal)
            .ShouldBe(["Backups", "ClusterNodes", "Database", "EventLog", "Federation", "Files", "HistoryJobs", "Licence", "Notifications", "Security"]);
    }

    [Fact]
    public async Task HLT_U_047_A_connection_fault_recovers_on_the_node_that_takes_the_connection_over()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        a.Integrations.Connection = IntegrationState.Connected;
        await _site.TicksAsync(0, 30, Ct);
        a.Integrations.Connection = IntegrationState.Faulted;
        await _site.TicksAsync(40, 60, Ct);
        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error"]);

        // A dies; B gets the connection's lease and connects.
        a.Alive = false;
        _site.Grant(b);
        await _site.TicksAsync(70, 80, Ct);
        b.Integrations.Connection = IntegrationState.Connected;
        await _site.TicksAsync(90, 150, Ct);

        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error", "health.recovered"]);
    }

    [Fact]
    public async Task HLT_U_048_A_connection_that_is_faulted_on_the_next_node_too_raises_no_second_event()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        a.Integrations.Connection = IntegrationState.Faulted;
        await _site.TicksAsync(0, 60, Ct);

        a.Alive = false;
        _site.Grant(b);
        b.Integrations.Connection = IntegrationState.Faulted;
        await _site.TicksAsync(70, 150, Ct);

        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error"]);
    }

    [Fact]
    public async Task HLT_U_050_A_connection_that_starts_neither_raises_nor_recovers_an_event()
    {
        var a = _site.Node("a");
        _site.Grant(a);
        a.Integrations.Since = At(0);
        a.Integrations.Connection = IntegrationState.Reconnecting;
        await _site.TicksAsync(0, 30, Ct);
        _site.Log.All.ShouldBeEmpty();

        var at = 40;

        // A connector that fails again and again: started, faulted, stopped for the next attempt.
        foreach (var state in new[] { IntegrationState.Faulted, IntegrationState.Stopped, IntegrationState.Reconnecting, IntegrationState.Faulted, IntegrationState.Reconnecting })
        {
            a.Integrations.Connection = state;
            await _site.TicksAsync(at, at, Ct);
            at += 10;
        }

        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error"]);
        a.Integrations.Connection = IntegrationState.Connected;
        await _site.TicksAsync(100, 100, Ct);
        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error", "health.recovered"]);
    }

    [Fact]
    public async Task HLT_U_051_The_fault_of_a_connection_that_no_node_has_any_more_ends_and_waits_for_a_silent_node()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        b.Integrations.Connection = IntegrationState.Faulted;
        await _site.TicksAsync(0, 40, Ct);
        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error"]);

        // B is not heard: it may still run the connection.
        b.Alive = false;
        await _site.TicksAsync(50, 300, Ct);
        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error"]);

        // B is back without the connection: it was disabled or deleted.
        b.Alive = true;
        b.Integrations.Connection = null;
        await _site.TicksAsync(310, 420, Ct);
        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error"], "a connection that moves is on no node for a while");
        await _site.TicksAsync(430, 450, Ct);
        _site.Log.Of(Integrations.ConnectionItem).ShouldBe(["health.error", "health.recovered"]);
    }

    [Fact]
    public async Task HLT_U_049_A_remote_host_connected_to_one_node_is_no_fault_on_the_others()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(b);

        // The registry of a node lists every paired host; without a session it is Unavailable there (IHO §7).
        a.Integrations.Host = IntegrationState.Connected;
        b.Integrations.Host = IntegrationState.Faulted;
        await _site.TicksAsync(0, 60, Ct);
        _site.Log.Of(Integrations.HostItem).ShouldBeEmpty();

        // No node has a session: one fault, not one per node.
        a.Integrations.Host = IntegrationState.Faulted;
        await _site.TicksAsync(70, 130, Ct);
        _site.Log.Of(Integrations.HostItem).ShouldBe(["health.error"]);

        // The host comes back on the other node.
        b.Integrations.Host = IntegrationState.Connected;
        await _site.TicksAsync(140, 200, Ct);
        _site.Log.Of(Integrations.HostItem).ShouldBe(["health.error", "health.recovered"]);
    }

    [Fact]
    public async Task HLT_U_086_A_node_that_does_not_hear_the_others_raises_no_fault_of_a_remote_host_at_once()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        a.Integrations.Host = IntegrationState.Faulted;
        b.Integrations.Host = IntegrationState.Connected;
        await _site.TicksAsync(0, 30, Ct);

        // NATS was down: the first snapshot after it is taken before the next one of B arrives.
        await a.TickAsync(80, Ct);
        await _site.TicksAsync(90, 110, Ct);
        _site.Log.All.ShouldBeEmpty();

        // B dies with the session, and the host does not come back.
        b.Alive = false;
        await _site.TicksAsync(120, 200, Ct);
        _site.Log.Of(Integrations.HostItem).ShouldBe(["health.error"]);
    }

    private sealed class Environment : IHealthEnvironment
    {
        public HealthNode Self { get; } = new(Guid.CreateVersion7(), "a", []);

        public IReadOnlyList<HealthNode> Members => [Self];

        public Guid SiteId => Guid.Empty;

        public string Version => "1.0.0";
    }

    /// <summary>A site of several nodes that measure the same database, licence and backups, on one snapshot channel and one event log.</summary>
    [Fact]
    public async Task HLT_U_063_Snapshots_come_every_period_while_the_log_does_not_answer()
    {
        var a = _site.Node("a");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);
        var silent = _site.Log.Silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _site.Licence = HealthStatus.Error;
        a.Cpu = 99;

        foreach (var second in Enumerable.Range(4, 20).Select(i => i * 10))
        {
            var tick = a.TickAsync(second, Ct);
            tick.IsCompleted.ShouldBeTrue($"the snapshot of second {second} waits for the event log");
            await tick;
            a.Sent!.At.ShouldBe(At(second));
        }

        _site.Licence = HealthStatus.Ok;
        a.Cpu = 0;
        await _site.TicksAsync(240, 500, Ct);
        _site.Log.All.ShouldBeEmpty();

        // NATS is back: everything once, each kind of item in its order.
        _site.Log.Silent = null;
        silent.SetResult();
        await Eventually.UntilAsync(() => _site.Log.All.Count == 4, because: "the waiting events leave", ct: Ct);
        _site.Log.Of("licence").ShouldBe(["health.error", "health.recovered"]);
        _site.Log.Of("node.a.cpu").ShouldBe(["health.error", "health.recovered"]);
        _site.Log.Duplicates.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HLT_U_064_A_stopping_node_publishes_what_waits_or_says_what_it_could_not(bool logAnswers)
    {
        var a = _site.Node("a");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);
        var silent = _site.Log.Silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _site.Licence = HealthStatus.Error;
        a.Cpu = 99;
        await _site.TicksAsync(40, 200, Ct);

        var stopping = a.StopAsync(Ct);
        stopping.IsCompleted.ShouldBeFalse("the stop waits for the events");
        if (logAnswers)
        {
            silent.SetResult();
        }
        else
        {
            _site.Time.Advance(EventPass.StopLimit);
        }

        await stopping;

        _site.Log.All.Count.ShouldBe(logAnswers ? 2 : 0);
        _site.Log.Duplicates.ShouldBe(0);
        a.Logs.WithEventId(3711).Count().ShouldBe(logAnswers ? 0 : 2, "one line for the node's events, one for the site's");
    }

    [Fact]
    public async Task HLT_U_065_An_event_waiting_when_the_lease_is_lost_is_published_by_the_next_node()
    {
        var a = _site.Node("a");
        var b = _site.Node("b");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);
        var silent = _site.Log.Silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _site.Licence = HealthStatus.Error;
        await _site.TicksAsync(40, 200, Ct);
        var waiting = a.Sent!.SiteReport!.Pending.ShouldHaveSingleItem();

        _site.Grant(b);
        _site.Log.Silent = null;
        await _site.TicksAsync(210, 230, Ct);
        silent.SetResult();

        _site.Log.All.ShouldBe([("health.error", "licence")]);
        _site.Log.Ids.ShouldBe([waiting.Id]);
        _site.Log.Duplicates.ShouldBe(0, "the send of the former node was given up");
    }

    [Fact]
    public async Task HLT_U_066_A_running_pass_publishes_no_event_before_its_snapshot_has_left()
    {
        var a = _site.Node("a");
        _site.Grant(a);
        await _site.TicksAsync(0, 30, Ct);
        var silent = _site.Log.Silent = new TaskCompletionSource();
        _site.Licence = HealthStatus.Error;
        await _site.TicksAsync(40, 200, Ct);

        // The first event is on its way; the log answers while the snapshot with the second one is still being sent.
        var sent = -1;
        _site.Sending = async () =>
        {
            _site.Sending = null;
            _site.Log.Silent = null;
            await Task.Run(silent.SetResult, Ct);
            await Eventually.UntilAsync(() => _site.Log.All.Count > 0, because: "the first event leaves", ct: Ct);
            sent = _site.Log.All.Count;
        };
        _site.Database = HealthStatus.Error;
        await a.TickAsync(210, Ct);

        sent.ShouldBe(1);
        await Eventually.UntilAsync(() => _site.Log.All.Count == 2, because: "the second event follows its snapshot", ct: Ct);
        _site.Log.All.ShouldBe([("health.error", "licence"), ("health.error", "db")]);
    }

    [Fact]
    public async Task HLT_U_067_A_node_event_keeps_its_id_when_its_answer_is_lost()
    {
        var a = _site.Node("a");
        await _site.TicksAsync(0, 30, Ct);
        _site.Log.StoresThenFails = true;
        a.Cpu = 99;
        await _site.TicksAsync(40, 200, Ct);
        _site.Log.StoresThenFails = false;
        await _site.TicksAsync(210, 220, Ct);

        _site.Log.All.ShouldBe([("health.error", "node.a.cpu")]);
        _site.Log.Duplicates.ShouldBeGreaterThan(0);
    }

    private sealed class Site : IDisposable, IHealthSnapshotChannel
    {
        private readonly LocalHealthSnapshotChannel _channel = new();
        private readonly List<TestNode> _nodes = [];

        public HealthStatus Licence { get; set; } = HealthStatus.Ok;

        public HealthStatus Database { get; set; } = HealthStatus.Ok;

        public HealthStatus Backups { get; set; } = HealthStatus.Ok;

        public decimal Latency { get; set; } = 5;

        public EventLog Log { get; } = new();

        public FakeTimeProvider Time { get; } = new();

        /// <summary>Gets or sets what happens while a snapshot is being sent.</summary>
        public Func<Task>? Sending { get; set; }

        /// <summary>Gets or sets a value indicating whether snapshots do not arrive.</summary>
        public bool SnapshotsLost { get; set; }

        public async ValueTask PublishAsync(NodeHealthSnapshot snapshot, CancellationToken ct)
        {
            if (Sending is { } sending)
            {
                await sending();
            }

            if (!SnapshotsLost)
            {
                await _channel.PublishAsync(snapshot, ct);
            }
        }

        public IDisposable Subscribe(Action<NodeHealthSnapshot> handler) => _channel.Subscribe(handler);

        public TestNode Node(string name)
        {
            var node = new TestNode(name, this, () => [.. _nodes.Select(n => n.Self)]);
            _nodes.Add(node);
            return node;
        }

        /// <summary>Gives the lease to a node; the former owner loses it.</summary>
        public void Grant(TestNode node)
        {
            foreach (var other in _nodes)
            {
                other.Lease.Lose();
            }

            node.Lease.Gain();
        }

        /// <summary>A snapshot of every living node every ten seconds, one second apart.</summary>
        public async Task TicksAsync(int from, int to, CancellationToken ct)
        {
            for (var second = from; second <= to; second += 10)
            {
                foreach (var (node, i) in _nodes.Select((n, i) => (n, i)))
                {
                    if (node.Alive)
                    {
                        await node.TickAsync(second + i, ct);
                    }
                }
            }
        }

        public void Dispose()
        {
            foreach (var node in _nodes)
            {
                node.Dispose();
            }
        }
    }

    private sealed class TestNode : IDisposable
    {
        private readonly NodeHealthMonitor _monitor;
        private readonly SiteHealthReporter _reporter;
        private readonly IDisposable _subscription;
        private readonly CancellationTokenSource _stop = new();
        private readonly ILoggerFactory _loggers;

        public TestNode(string name, Site site, Func<IReadOnlyList<HealthNode>> members)
        {
            Self = new HealthNode(Guid.CreateVersion7(), name, []);
            _loggers = LoggerFactory.Create(b => b.AddProvider(Logs));
            var evaluator = new ThresholdEvaluator(() => ThresholdSet.Defaults);
            _reporter = new SiteHealthReporter(Self, Lease, site, members, evaluator, site.Log, site.Time, _loggers.CreateLogger<SiteHealthReporter>());
            _monitor = new NodeHealthMonitor(Self,
                [
                    new SiteCollector(() =>
                    [
                        Reported("licence", site.Licence), Reported("db", site.Database), Reported("backups", site.Backups),
                        One("db.latency", HealthMetrics.DbLatencyP95, site.Latency),
                    ]),
                    new IntegrationsCollector(Integrations),
                    new Collector("cpu", HealthCategories.Node, () => [One($"node.{name}.cpu", HealthMetrics.NodeCpu, Cpu)]),
                ],
                evaluator, site, [new SystemEventTransitionSink(site.Log, _loggers.CreateLogger<SystemEventTransitionSink>(), site.Time)], [],
                _loggers.CreateLogger<NodeHealthMonitor>(), _reporter);
            _subscription = site.Subscribe(s => Sent = s.Node.Id == Self.Id ? s : Sent);
            _ = _reporter.RunAsync(_stop.Token);
        }

        public HealthNode Self { get; }

        public LogCollector Logs { get; } = new();

        public ManualLease Lease { get; } = new();

        public bool Alive { get; set; } = true;

        public decimal Cpu { get; set; }

        public Integrations Integrations { get; } = new();

        public NodeHealthSnapshot? Sent { get; private set; }

        public Task StopAsync(CancellationToken ct) => _monitor.StopAsync(ct);

        public async Task TickAsync(double second, CancellationToken ct)
        {
            await Eventually.UntilAsync(() => _reporter.HoldsLease == Lease.IsGranted, because: "the reporter follows its lease", ct: ct);
            await _monitor.RunOnceAsync(At(second), ct);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _subscription.Dispose();
            _reporter.Dispose();
            _monitor.Dispose();
            Lease.Dispose();
            _loggers.Dispose();
            Logs.Dispose();
            _stop.Dispose();
        }
    }

    /// <summary>One connection and one remote host as a node sees them; null: not on this node.</summary>
    private sealed class Integrations : IIntegrationHealthSource
    {
        private static readonly Guid _connection = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
        private static readonly Guid _host = Guid.Parse("00000000-0000-0000-0000-0000000000f1");

        public static string ConnectionItem => $"connection.{_connection:N}";

        public static string HostItem => $"host.{_host:N}";

        public IntegrationState? Connection { get; set; }

        public IntegrationState? Host { get; set; }

        /// <summary>Gets or sets since when the connection is in its state: the default is long ago.</summary>
        public DateTimeOffset Since { get; set; } = DateTimeOffset.UnixEpoch;

        public IReadOnlyList<ConnectionSample> Connections() =>
            Connection is { } state ? [new ConnectionSample(_connection, "c", state, Since, null, false, false)] : [];

        public IReadOnlyList<HostSample> Hosts() => Host is { } state ? [new HostSample(_host, "h", state, DateTimeOffset.UnixEpoch, 0, Remote: true)] : [];
    }

    private sealed class SiteCollector(Func<IReadOnlyList<HealthReading>> read) : IHealthCollector
    {
        public string Name => "site";

        public string Category => HealthCategories.Licence;

        public HealthScope Scope => HealthScope.Site;

        public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct) => ValueTask.FromResult(read());
    }

    /// <summary>A lease given and taken by the test.</summary>
    private sealed class ManualLease : ILeaseGate, IDisposable
    {
        private readonly Lock _gate = new();
        private TaskCompletionSource<CancellationToken> _granted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? _lost;

        public void Dispose() => _lost?.Dispose();

        public bool IsGranted => Volatile.Read(ref _lost) is not null;

        public void Gain()
        {
            lock (_gate)
            {
                _lost = new CancellationTokenSource();
                _granted.SetResult(_lost.Token);
            }
        }

        public void Lose()
        {
            CancellationTokenSource? lost;
            lock (_gate)
            {
                lost = _lost;
                if (lost is null)
                {
                    return;
                }

                _lost = null;
                _granted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            lost.Cancel();
            lost.Dispose();
        }

        public async ValueTask<CancellationToken> WaitUntilHeldAsync(string lease, CancellationToken ct)
        {
            lease.ShouldBe(SiteHealthReporter.LeaseName);
            Task<CancellationToken> granted;
            lock (_gate)
            {
                granted = _granted.Task;
            }

            return await granted.WaitAsync(ct);
        }
    }

    /// <summary>The system stream: an id is stored once. The node's events and the site's are published at the same time.</summary>
    private sealed class EventLog : ISystemEventPublisher
    {
        private readonly Lock _gate = new();
        private readonly HashSet<Guid> _ids = [];
        private readonly List<IReadOnlyDictionary<string, WpValue>> _payloads = [];

        public bool Unavailable { get; set; }

        /// <summary>Gets or sets what every append waits for: NATS is away and the log does not answer.</summary>
        public TaskCompletionSource? Silent { get; set; }

        /// <summary>Gets or sets a value indicating whether the event is stored but its acknowledgement is lost.</summary>
        public bool StoresThenFails { get; set; }

        public int Duplicates { get; private set; }

        public IReadOnlyCollection<Guid> Ids => _ids;

        public List<(string Kind, string Item)> All { get; } = [];

        public IEnumerable<string> Of(string item) => All.Where(e => e.Item == item).Select(e => e.Kind);

        public IReadOnlyDictionary<string, WpValue> PayloadOf(int index) => _payloads[index];

        public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
            PublishAsync(Guid.CreateVersion7(), kind, payload, relatedEntity, origin, ct);

        public async ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
        {
            if (Silent is { } silent)
            {
                await silent.Task.WaitAsync(ct);
            }

            lock (_gate)
            {
                if (!Unavailable)
                {
                    if (_ids.Add(eventId))
                    {
                        All.Add((kind, payload["item"].AsString()));
                        _payloads.Add(payload);
                    }
                    else
                    {
                        Duplicates++;
                    }
                }
            }

            if (Unavailable || StoresThenFails)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable("down"));
            }
        }
    }
}
