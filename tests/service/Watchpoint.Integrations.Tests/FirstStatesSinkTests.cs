using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.Integrations.Tests;

/// <summary>The first states of the devices after a connect, and what must not wait behind them (spec IRT §8.3).</summary>
[Trait("layer", "U")]
[Trait("spec", "IRT")]
public sealed class FirstStatesSinkTests
{
    private const string Position = "doorPosition.position";
    private const string Lock = "lock.locked";
    private const string Forced = "doorPosition.forced";

    private static readonly TimeSpan _step = TimeSpan.FromMilliseconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IRT_U_170_An_event_does_not_wait_behind_the_first_states_of_other_devices(bool clustered)
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 2_000, clustered);
        var pipeline = new TaskCompletionSource();
        h.Ingest.HoldBatch = b => b.Any(o => o.FirstState) ? pipeline.Task : null;
        s.Sink.OnConnection(ConnectorStatus.Connected);
        for (var i = 1; i < 2_000; i++)
        {
            s.Sink.ReportProperty(s.Key(i), Position, WpValue.Enum("closed"));
        }

        await Eventually.UntilAsync(() => h.Ingest.Calls > 0, because: "the first states are on their way", ct: Ct);
        s.Sink.ReportEvent(s.Key(0), Forced);
        await h.AdvanceUntilAsync(() => h.Ingest.All.Any(o => o.Kind == ObservationKind.Event), _step, "the event goes beside them");

        s.Counters.Accepted.ShouldBeLessThan(2_000);
        pipeline.SetResult();
        await h.AdvanceUntilAsync(() => s.Counters.Accepted == 2_000, _step, "all are there");
        h.Ingest.All.Count(o => o.FirstState).ShouldBe(1_999);
    }

    [Fact]
    public async Task IRT_U_171_A_newer_report_takes_the_waiting_first_states_of_its_device_with_it()
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 600, clustered: false);
        var pipeline = new TaskCompletionSource();
        h.Ingest.HoldBatch = b => b.Any(o => o.FirstState) ? pipeline.Task : null;
        s.Sink.OnConnection(ConnectorStatus.Connected);
        for (var i = 0; i < 600; i++)
        {
            s.Sink.ReportProperty(s.Key(i), Position, WpValue.Enum("closed"));
            s.Sink.ReportProperty(s.Key(i), Lock, WpValue.Bool(true));
        }

        await Eventually.UntilAsync(() => h.Ingest.Calls == 1, because: "the first 500 are being sent", ct: Ct);
        s.Sink.ReportEvent(s.Key(599), Forced);
        s.Sink.ReportEvent(s.Key(0), Forced);
        await h.AdvanceUntilAsync(() => h.Ingest.Calls == 2, _step, "the event of the device that waits");

        h.Ingest.Batches[1].Select(o => (o.Device, o.Property?.Value ?? "event", o.FirstState)).ShouldBe(
            [(s.Id(599), Position, false), (s.Id(599), Lock, false), (s.Id(599), "event", false)]);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        h.Ingest.Calls.ShouldBe(2, "the event of a device whose first state is being sent must not overtake it");

        pipeline.SetResult();
        await h.AdvanceUntilAsync(() => s.Counters.Accepted == 1_202, _step, "all are there");
        h.Ingest.All.Where(o => o.Device == s.Id(0)).Select(o => o.Property?.Value ?? "event").ShouldBe([Position, Lock, "event"]);
        h.Ingest.All.Select(o => o.Id).ShouldBeUnique();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    [InlineData(true, 5)]
    [InlineData(true, 6)]
    public async Task IRT_U_172_The_reports_of_a_device_keep_their_order_and_none_is_lost_or_doubled(bool clustered, int seed)
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 60, clustered, known: 40);
        var random = new Random(seed);
        var ingest = s.UseLoadIngest(new LoadIngest(random));
        var reported = Enumerable.Range(0, 60).Select(_ => new List<(string, string)>()).ToArray();
        var events = 0;
        s.Sink.OnConnection(ConnectorStatus.Connected);
        for (var step = 0; step < 6_000; step++)
        {
            var device = random.Next(60);
            switch (random.Next(20))
            {
                case 0:
                    var n = (++events).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    reported[device].Add(("event", n));
                    s.Sink.ReportEvent(s.Key(device), Forced, new Dictionary<string, WpValue> { ["n"] = WpValue.String(n) });
                    break;
                case 1 when random.Next(20) == 0:
                    s.Sink.OnCommand(s.Key(device));
                    break;
                case 2 when step % 7 == 0:
                    s.Sink.OnConnection(ConnectorStatus.Disconnected);
                    s.Sink.OnConnection(ConnectorStatus.Connected);
                    break;
                case 3:
                    var up = random.Next(2) == 0 ? Connectivity.Online : Connectivity.Offline;
                    reported[device].Add(("health", up.ToString()));
                    s.Sink.ReportDeviceHealth(s.Key(device), up);
                    break;
                default:
                    var (path, value) = ("p" + random.Next(4) + ".value", random.Next(3).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    reported[device].Add((path, value));
                    s.Sink.ReportProperty(s.Key(device), path, WpValue.String(value));
                    break;
            }

            if (random.Next(8) == 0)
            {
                ingest.ReleaseOne();
                h.Clock.Advance(TimeSpan.FromMilliseconds(random.Next(40)));
                if (random.Next(3) == 0)
                {
                    // The sender has its turn, however busy the machine is. What is held until the import is not for it to send.
                    var held = step <= 2_000 ? s.Sink.HeldTotal : 0;
                    await h.AdvanceUntilAsync(() => ingest.UnderWay > 0 || s.Sink.Buffered == held, TimeSpan.FromMilliseconds(20), "a batch is under way");
                }
            }

            if (step == 2_000)
            {
                // The devices that were not imported yet: what was reported of them is held until now.
                s.ImportAll();
            }

            if (step == 4_000)
            {
                // The connection gets another instance, which reports everything anew.
                ingest.Open = true;
                var close = s.Sink.CloseAsync(TimeSpan.FromHours(1));
                await h.AdvanceUntilAsync(() => close.IsCompleted, _step, "the first instance ends");
                await close;
                ingest.Open = false;
                s.Replace(ingest);
                s.Sink.OnConnection(ConnectorStatus.Connected);
            }
        }

        ingest.Open = true;
        await h.AdvanceUntilAsync(() => s.Sink.Buffered == 0, _step, "all are there");

        ingest.Broken.ShouldBeEmpty("two batches under way never have the same device");
        ingest.Taken.Select(o => o.Id).ShouldBeUnique();
        ingest.Taken.Count(o => o.FirstState).ShouldBeGreaterThan(100, "the load has enough of them");
        for (var i = 0; i < 60; i++)
        {
            var id = s.Id(i);
            Changes(ingest.Taken.Where(o => o.Device == id).Select(Shape)).ShouldBe(Changes(reported[i]), $"device {i}, seed {seed}");
        }
    }

    [Fact]
    public async Task IRT_U_173_What_is_not_certain_to_be_a_first_state_is_none()
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 10, clustered: false);
        s.Sink.ReportProperty(s.Key(0), Position, WpValue.Enum("closed"));
        await h.AdvanceUntilAsync(() => s.Counters.Accepted == 1, _step, "a connector that never says it is connected");

        s.Sink.OnConnection(ConnectorStatus.Degraded);
        s.Sink.ReportProperty(s.Key(1), Position, WpValue.Enum("closed"));
        s.Sink.ReportEvent(s.Key(2), Forced);
        s.Sink.ReportProperty(s.Key(3), Position, WpValue.Enum("closed"), causedByCommand: Guid.NewGuid());
        s.Sink.ReportProperty(s.Key(4), Position, WpValue.Enum("closed"));
        s.Sink.ReportProperty(s.Key(4), Position, WpValue.Enum("open"));
        s.Sink.OnCommand(s.Key(5));
        s.Sink.ReportProperty(s.Key(5), Position, WpValue.Enum("closed"));
        s.Sink.ReportServerProperty("root", "system.version", WpValue.String("1"));
        s.Sink.ReportServerHealth("root", Connectivity.Online);
        s.Sink.ReportDeviceHealth(s.Key(6), Connectivity.Online);
        await h.AdvanceUntilAsync(() => s.Counters.Accepted == 10, _step, "all are there");

        h.Ingest.All.Where(o => o.FirstState).Select(o => o.Device).ShouldBe([s.Id(1), s.Id(6)]);
        s.Sink.ReportProperty(s.Key(1), Position, WpValue.Enum("closed"));
        h.Clock.Advance(ObservationSink.CommandWindow);
        s.Sink.ReportProperty(s.Key(5), Lock, WpValue.Bool(true));
        await h.AdvanceUntilAsync(() => s.Counters.Accepted == 12, _step, "all are there");
        h.Ingest.All.Where(o => o.FirstState).Select(o => (o.Device, o.Property?.Value)).ShouldBe(
            [(s.Id(1), Position), (s.Id(6), null), (s.Id(5), Lock)], "the second report of a property is none, a command is over after a minute");
    }

    [Fact]
    public async Task IRT_U_174_What_was_reported_is_forgotten_with_the_connection_and_the_device()
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 10, clustered: false);
        s.Sink.OnConnection(ConnectorStatus.Connected);
        for (var i = 0; i < 10; i++)
        {
            s.Sink.ReportProperty(s.Key(i), Position, WpValue.Enum("closed"));
            s.Sink.ReportDeviceHealth(s.Key(i), Connectivity.Online);
        }

        s.Sink.RememberedReported.ShouldBe(20);
        s.ImportFirst(4);
        s.Sink.RememberedReported.ShouldBe(8, "six devices are gone");
        s.Sink.OnConnection(ConnectorStatus.Degraded);
        s.Sink.RememberedReported.ShouldBe(8, "still the same connection");
        s.Sink.OnConnection(ConnectorStatus.Connecting);
        s.Sink.RememberedReported.ShouldBe(0);
        s.Sink.ReportProperty(s.Key(0), Position, WpValue.Enum("closed"));
        s.Sink.RememberedReported.ShouldBe(0, "nothing is remembered while the connection is down");
    }

    [Fact]
    public async Task IRT_U_175_A_flush_waits_for_the_first_states_of_the_devices_it_asks_for_only()
    {
        await using var h = new ConnectionHarness();
        var s = new Setup(h, 10, clustered: false);
        var pipeline = new TaskCompletionSource();
        h.Ingest.HoldBatch = b => b.Any(o => o.FirstState) ? pipeline.Task : null;
        s.Sink.OnConnection(ConnectorStatus.Connected);
        s.Sink.ReportProperty(s.Key(0), Position, WpValue.Enum("closed"));
        s.Sink.ReportEvent(s.Key(1), Forced);

        await s.Sink.FlushAsync(Ct).AsTask().WaitAsync(TestTimeouts.Default, Ct);
        s.Counters.Accepted.ShouldBe(1);
        (s.Sink.IsOnItsWay("root", "d0"), s.Sink.IsOnItsWay("root", "d1")).ShouldBe((true, false));
        await s.Sink.FlushAsync([s.Key(1)], Ct).AsTask().WaitAsync(TestTimeouts.Default, Ct);

        var asked = s.Sink.FlushAsync([s.Key(0)], Ct).AsTask();
        var settle = s.Sink.SettleAsync("root", "d0", Ct);
        await Eventually.UntilAsync(() => h.Ingest.Calls == 2, because: "a flush sends at once", ct: Ct);
        (asked.IsCompleted, settle.IsCompleted).ShouldBe((false, false), "a crash now loses the report");
        pipeline.SetResult();
        await asked.WaitAsync(TestTimeouts.Default, Ct);
        await settle.WaitAsync(TestTimeouts.Default, Ct);
        s.Sink.IsOnItsWay("root", "d0").ShouldBeFalse();

        // At the end all are waited for, and who still waits then is told.
        h.Ingest.HoldBatch = _ => new TaskCompletionSource().Task;
        s.Sink.ReportProperty(s.Key(2), Position, WpValue.Enum("closed"));
        var lost = s.Sink.SettleAsync("root", "d2", Ct);
        var close = s.Sink.CloseAsync(TimeSpan.FromSeconds(5));
        await h.AdvanceUntilAsync(() => close.IsCompleted, TimeSpan.FromSeconds(1), "the sink ends");
        await close;
        await Should.ThrowAsync<OperationCanceledException>(() => lost);
        s.Counters.Rejected.ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_176_The_partitions_share_the_batch_and_one_without_an_owner_does_not_stop_the_others()
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 5_000, clustered: true);
        var ingest = s.UseLoadIngest(new LoadIngest(new Random(1)) { Stuck = [.. Enumerable.Range(0, 20)] });
        s.Sink.OnConnection(ConnectorStatus.Connected);
        for (var i = 0; i < 5_000; i++)
        {
            s.Sink.ReportProperty(s.Key(i), Position, WpValue.Enum("closed"));
        }

        await Eventually.UntilAsync(() => ingest.UnderWay >= 450, because: "a batch is under way", ct: Ct);
        ingest.UnderWay.ShouldBeLessThanOrEqualTo(ObservationSink.BatchSize);
        ingest.Open = true;
        var free = Enumerable.Range(0, 5_000).Count(i => Partitioning.Of(s.Id(i)) >= 20);
        await h.AdvanceUntilAsync(() => ingest.Taken.Count == free, TimeSpan.FromMilliseconds(100), "all but those of the partitions without an owner");
        ingest.Stuck = [];
        await h.AdvanceUntilAsync(() => ingest.Taken.Count == 5_000, TimeSpan.FromMilliseconds(100), "all are there");
    }

    [Fact]
    public async Task IRT_U_177_First_states_that_take_long_are_logged_once()
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 3, clustered: false);
        var pipeline = new TaskCompletionSource();
        h.Ingest.HoldBatch = _ => pipeline.Task;
        s.Sink.OnConnection(ConnectorStatus.Connected);
        for (var i = 0; i < 3; i++)
        {
            s.Sink.ReportProperty(s.Key(i), Position, WpValue.Enum("closed"));
        }

        await h.AdvanceUntilAsync(() => h.Ingest.Calls == 1, _step, "they are sent");
        h.Clock.Advance(ObservationSink.LongFirstStates + TimeSpan.FromSeconds(1));
        pipeline.SetResult();
        await h.AdvanceUntilAsync(() => s.Counters.Accepted == 3, _step, "all are there");
        await Eventually.UntilAsync(() => h.Logs.WithEventId(1911).Count() == 1, because: "it is said", ct: Ct);

        s.Sink.OnConnection(ConnectorStatus.Disconnected);
        s.Sink.OnConnection(ConnectorStatus.Connected);
        s.Sink.ReportProperty(s.Key(0), Position, WpValue.Enum("closed"));
        await h.AdvanceUntilAsync(() => s.Counters.Accepted == 4 && s.Sink.Buffered == 0, _step, "quick this time");
        h.Logs.WithEventId(1911).Count().ShouldBe(1);
    }

    [Fact]
    public async Task IRT_U_178_A_device_with_a_command_does_not_wait_and_each_connect_brings_first_states_anew()
    {
        await using var h = new ConnectionHarness();
        var pipeline = new TaskCompletionSource();
        h.Ingest.HoldBatch = b => b.Any(o => o.FirstState) ? pipeline.Task : null;
        h.Host.Configure = c => c.OnExecute = (command, _) =>
        {
            c.Context.Sink.ReportProperty(command.Target.Key, Position, WpValue.Enum("open"));
            return ValueTask.FromResult(ConnectorCommandResult.Succeeded());
        };
        var id = await h.CreateAsync();
        var server = h.Registry.AddServer(id, "root");
        var doors = Enumerable.Range(0, 700).Select(i => h.Registry.AddDevice(server, "d" + i)).ToList();
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var connector = h.Host.Created.ShouldHaveSingleItem();
        foreach (var door in doors)
        {
            connector.Context.Sink.ReportProperty(new DeviceKey("root", door.NativeId), Position, WpValue.Enum("closed"));
        }

        await h.AdvanceUntilAsync(() => h.Ingest.All.Count(o => o.FirstState) == 500, _step, "a batch of first states is under way");
        var result = await h.Manager.ExecuteAsync(id, ConnectionRuntimeTests.Command("d699", h.Clock.GetUtcNow().AddSeconds(5)), Ct);
        await h.AdvanceUntilAsync(() => h.Ingest.All.Any(o => o.Value == WpValue.Enum("open")), _step, "the state that confirms the command");

        result.Outcome.ShouldBe(CommandOutcome.Succeeded);
        h.Ingest.All.Where(o => o.Device == doors[699].Id).Select(o => (o.Value.AsEnum(), o.FirstState)).ShouldBe([("closed", false), ("open", false)]);
        pipeline.SetResult();
        await h.AdvanceUntilAsync(() => h.Ingest.All.Count(o => o.Property is not null) == 701, _step, "all are there");

        connector.Context.Health.Report(ConnectorStatus.Disconnected);
        connector.Context.Health.Report(ConnectorStatus.Connected);
        connector.Context.Sink.ReportProperty(new DeviceKey("root", "d0"), Position, WpValue.Enum("closed"));
        await h.AdvanceUntilAsync(() => h.Ingest.All.Count(o => o.Device == doors[0].Id) == 2, _step, "again");
        h.Ingest.All.Last(o => o.Device == doors[0].Id).FirstState.ShouldBeTrue();
    }

    [Fact]
    public async Task IRT_U_179_Commands_to_very_many_devices_do_not_look_at_all_of_them_again_and_again()
    {
        await using var h = new ConnectionHarness();
        var clock = new CountingClock();
        await using var s = new Setup(h, 20_000, clustered: false, clock: clock);
        DeviceKey[] all = [.. Enumerable.Range(0, 20_000).Select(s.Key)];
        var before = clock.Asked;
        foreach (var device in all[..10_000])
        {
            s.Sink.OnCommand(device);
        }

        (clock.Asked - before).ShouldBeLessThan(50_000, "a few looks at the time for each device");

        // All in one batch, as a command to a whole site is given.
        before = clock.Asked;
        s.Sink.OnCommand(all[10_000..]);
        (clock.Asked - before).ShouldBeLessThan(50_000);
    }

    [Fact]
    public async Task IRT_U_180_A_flush_that_was_asked_for_does_not_hurry_later_first_states()
    {
        await using var h = new ConnectionHarness();
        await using var s = new Setup(h, 10, clustered: false);
        using var sender = new ManualResetEventSlim();
        h.Ingest.HoldBatch = b =>
        {
            sender.Wait(TestTimeouts.Container, Ct);
            return null;
        };
        s.Sink.OnConnection(ConnectorStatus.Connected);
        s.Sink.ReportEvent(s.Key(0), Forced);
        await h.AdvanceUntilAsync(() => h.Ingest.Calls == 1, _step, "the sender is busy");

        // A flush asks for the first state, and an event takes it with it before the sender comes to it.
        s.Sink.ReportProperty(s.Key(1), Position, WpValue.Enum("closed"));
        var flush = s.Sink.FlushAsync([s.Key(1)], Ct).AsTask();
        s.Sink.ReportEvent(s.Key(1), Forced);
        sender.Set();
        await h.AdvanceUntilAsync(() => flush.IsCompleted && s.Sink.Buffered == 0, _step, "all are there");
        await flush;
        h.Ingest.All.ShouldNotContain(o => o.FirstState);

        // The next ones are collected for a moment again.
        var calls = h.Ingest.Calls;
        s.Sink.ReportProperty(s.Key(2), Position, WpValue.Enum("closed"));
        await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
        h.Ingest.Calls.ShouldBe(calls, "the clock stands still");
        await h.AdvanceUntilAsync(() => h.Ingest.Calls > calls, _step, "it is sent");
        h.Ingest.All[^1].FirstState.ShouldBeTrue();
    }

    private static (string, string) Shape(Observation o) => o.Kind switch
    {
        ObservationKind.Event => ("event", o.Payload!["n"].AsString()),
        ObservationKind.Health => ("health", o.Health!.Connectivity.ToString()),
        _ => (o.Property!.Value.Value, o.Value.AsString()),
    };

    /// <summary>The reports without those that say the same as the one before of the same property: of a first state that waits, the last such report is sent.</summary>
    private static List<(string, string)> Changes(IEnumerable<(string Path, string Value)> reports)
    {
        Dictionary<string, string> last = [];
        List<(string, string)> changes = [];
        foreach (var (path, value) in reports)
        {
            if (!last.TryGetValue(path, out var before) || before != value)
            {
                last[path] = value;
                changes.Add((path, value));
            }
        }

        return changes;
    }

    /// <summary>The time of the machine, and how often it was asked for.</summary>
    private sealed class CountingClock : TimeProvider
    {
        private long _asked;

        public long Asked => Interlocked.Read(ref _asked);

        public override long GetTimestamp()
        {
            Interlocked.Increment(ref _asked);
            return base.GetTimestamp();
        }
    }

    /// <summary>A sink with devices d0, d1… of which the first ones are in the map.</summary>
    private sealed class Setup : IAsyncDisposable
    {
        private readonly ConnectionHarness _h;
        private readonly ConnectionId _connection = ConnectionId.New();
        private readonly List<Watchpoint.Registry.Contracts.Device> _devices;
        private readonly MappedServer _server;
        private readonly DeviceMap _map;
        private readonly bool _clustered;
        private readonly TimeProvider _clock;
        private readonly List<ObservationSink> _sinks = [];

        public Setup(ConnectionHarness h, int devices, bool clustered, int? known = null, TimeProvider? clock = null)
        {
            (_h, _clustered, _clock) = (h, clustered, clock ?? h.Clock);
            var server = h.Registry.AddServer(_connection, "root");
            _devices = [.. Enumerable.Range(0, devices).Select(i => h.Registry.AddDevice(server, "d" + i))];
            _server = DeviceMapSnapshot.Load(h.Registry, _connection).Servers["root"];
            _map = new DeviceMap(h.Logger, _connection.Value);
            _map.Update(Of(known ?? devices));
            if (known is null)
            {
                _map.MarkRebuilt();
            }

            Sink = Build(h.Ingest);
        }

        public ConnectionCounterSource Counters { get; } = new();

        public ObservationSink Sink { get; private set; }

        public DeviceKey Key(int i) => new("root", _devices[i].NativeId);

        public DeviceId Id(int i) => _devices[i].Id;

        public LoadIngest UseLoadIngest(LoadIngest ingest)
        {
            Sink = Build(ingest);
            return ingest;
        }

        public void Replace(IObservationIngest ingest) => Sink = Build(ingest);

        public void ImportAll() => ImportFirst(_devices.Count);

        public void ImportFirst(int count)
        {
            _map.Update(Of(count));
            _map.MarkRebuilt();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var sink in _sinks)
            {
                await sink.DisposeAsync();
            }
        }

        private DeviceMapSnapshot Of(int count) => new([_server], _devices.Take(count).Select(d => (d, "root")));

        private ObservationSink Build(IObservationIngest ingest)
        {
            _sinks.Add(new ObservationSink(_connection, ingest, _map, Counters, _ => { }, _h.Options.SinkBuffer, _h.Options.UnknownDeviceHold, _clock, _h.Logger,
                clustered: _clustered));
            return _sinks[^1];
        }
    }

    /// <summary>An ingest that takes batches in any order, when the test says so.</summary>
    private sealed class LoadIngest(Random random) : IObservationIngest
    {
        private readonly Lock _lock = new();
        private readonly List<(IReadOnlyList<Observation> Batch, TaskCompletionSource Done)> _waiting = [];
        private readonly List<Observation> _taken = [];
        private bool _open;
        private HashSet<int> _stuck = [];

        /// <summary>Gets the devices that were in two batches at once.</summary>
        public List<DeviceId?> Broken { get; } = [];

        public IReadOnlyList<Observation> Taken
        {
            get
            {
                lock (_lock)
                {
                    return [.. _taken];
                }
            }
        }

        public int UnderWay
        {
            get
            {
                lock (_lock)
                {
                    return _waiting.Sum(w => w.Batch.Count);
                }
            }
        }

        /// <summary>Gets or sets a value indicating whether every batch is taken at once.</summary>
        public bool Open
        {
            get => _open;
            set
            {
                lock (_lock)
                {
                    _open = value;
                    TakeAll();
                }
            }
        }

        /// <summary>Gets or sets the partitions that take nothing.</summary>
        public HashSet<int> Stuck
        {
            get => _stuck;
            set
            {
                lock (_lock)
                {
                    _stuck = value;
                    TakeAll();
                }
            }
        }

        public void ReleaseOne()
        {
            lock (_lock)
            {
                if (_waiting.Count > 0)
                {
                    Take(random.Next(_waiting.Count));
                }
            }
        }

        public async ValueTask<IngestResult> IngestAsync(IReadOnlyList<Observation> batch, CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                Broken.AddRange(batch.Select(o => o.Device).Distinct().Intersect(_waiting.SelectMany(w => w.Batch).Select(o => o.Device)));
                _waiting.Add((batch, done));
                TakeAll();
            }

            await done.Task.WaitAsync(ct);
            return new IngestResult(batch.Count, 0, 0, []);
        }

        private void TakeAll()
        {
            for (var i = _waiting.Count - 1; _open && i >= 0; i--)
            {
                if (_stuck.Count == 0 || !_stuck.Contains(Partitioning.Of(_waiting[i].Batch[0].Device!.Value)))
                {
                    Take(i);
                }
            }
        }

        private void Take(int i)
        {
            var (batch, done) = _waiting[i];
            _waiting.RemoveAt(i);
            _taken.AddRange(batch);
            done.SetResult();
        }
    }
}
