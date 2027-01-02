using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Events.Internal.Export;
using Watchpoint.Events.Internal.Live;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Time;
using Xunit;
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using EventQuery = Watchpoint.Events.Contracts.EventQuery;

namespace Watchpoint.Events.Tests;

public sealed class HealthDerivationTests
{
    private readonly ILogRecordTypeRegistry _registry = T.Registry();
    private readonly FakeServers _servers = new();
    private readonly FakeStates _states = new();

    private static List<LogEnvelope> Run(HealthEventDeriver deriver, params LogRecord[] records)
    {
        List<LogEnvelope> emitted = [];
        foreach (var record in records)
        {
            deriver.Process(record.Envelope.P, [record], emitted.Add);
        }

        return emitted;
    }

    private HealthEventDeriver Deriver() => new(_registry, _servers, _states);

    [Fact]
    public void EVT_U_001_Device_event_record_is_projected_with_source_snapshot_and_title()
    {
        var sources = new FakeSources();
        sources.Devices[T.Door] = new ResolvedSource(T.Source(), T.DoorType);
        var catalog = new FakeCatalog();
        catalog.Types[T.DoorType] = T.Type("doorPosition.forced");
        var projector = new RecordProjector(_registry, sources, new PersonalData(catalog));
        var body = new EventRecordBody("doorPosition.forced", new Dictionary<string, WpValue> { ["zone"] = WpValue.String("A") }, Severity.Warning);
        var envelope = new LogEnvelope(
            Guid.CreateVersion7(), RecordKinds.Event, T.Now, null, Partitioning.Of(T.Door), T.Door, null, RecordOrigin.System, RecordCorrelation.None,
            _registry.SerializeBody(RecordKinds.Event, body));

        var e = projector.Project(new LogRecord(7, envelope))!;

        e.Kind.ShouldBe("doorPosition.forced");
        e.Category.ShouldBe(EventCategory.Device);
        e.Source!.DisplayName.ShouldBe("Main door");
        e.Source.LocationNames.ShouldBe(["Site", "Floor 1"]);
        e.Title.Key.ShouldBe("capabilities.doorPosition.events.forced.title");
        e.Title.Args["device"].ShouldBe("Main door");
        e.Title.Args["zone"].ShouldBe("A");
    }

    [Fact]
    public async Task EVT_U_067_An_event_of_a_script_is_in_the_system_stream_with_its_script_and_shows_the_title_of_its_author()
    {
        var log = new RecordingLog();
        var cause = new ScriptCause(ScriptId.New(), ScriptRunId.New(), 2);
        var definition = SystemEventDefinition.Create("script.doors.roomFull", Severity.Warning, ["guest"], ("count", "integer"), ("guest", "string")) with { Title = "Room is full" };
        var id = Guid.CreateVersion7();

        await new ScriptEvents(log, _registry, TimeProvider.System).EmitAsync(id, definition, new Dictionary<string, WpValue> { ["count"] = WpValue.Int(12), ["guest"] = WpValue.String("Ana") }, cause, TestContext.Current.CancellationToken);

        var (stream, record) = log.Global.ShouldHaveSingleItem();
        (stream, record.Id, record.Kind, record.Origin, record.Corr).ShouldBe(
            (LogStream.Sys, id, HistoryRecordKinds.SysEvent, new RecordOrigin(RecordOriginType.Script, cause.Id.Value), new RecordCorrelation(Script: cause)));
        var shown = new RecordProjector(_registry, new FakeSources(), new PersonalData(new FakeCatalog())).Project(new LogRecord(1, record))!;
        (shown.Kind, shown.Category, shown.Severity, shown.Title.Key).ShouldBe(("script.doors.roomFull", EventCategory.System, Severity.Warning, "events.script.title"));
        shown.Title.Args.ShouldHaveSingleItem().Value.ShouldBe("Room is full");
    }

    [Fact]
    public void EVT_U_068_Scripts_declare_their_own_events_and_never_one_of_the_product()
    {
        var catalogue = new SystemEventCatalogue();
        var changes = 0;
        catalogue.Changed += (_, _) => changes++;
        static SystemEventDefinition Event(string kind, string title = "x") => SystemEventDefinition.Create(kind, Severity.Normal, []) with { Title = title };
        catalogue.Register(SystemEventDefinition.Create("health.degraded", Severity.Warning, []));

        Should.Throw<ArgumentException>(() => catalogue.Register(Event("script.doors.full")));
        Should.Throw<ArgumentException>(() => catalogue.Replace([Event("script.doors.full"), Event("health.degraded")]));
        catalogue.Find("script.doors.full").ShouldBeNull();

        catalogue.Replace([Event("script.doors.full"), Event("script.doors.empty")]);
        catalogue.Replace([Event("script.doors.full", "Full"), Event("script.doors.empty")]);
        changes.ShouldBe(1, "the same kinds with another title");
        catalogue.Find("script.doors.full")!.Title.ShouldBe("Full");
        catalogue.All.Select(d => d.Kind).ShouldBe(["health.degraded", "script.doors.empty", "script.doors.full"]);
        new EventTypeLister(new FakeCatalog(), catalogue).List().Select(e => (e.Kind, e.Title)).ShouldContain(("script.doors.full", "Full"));

        // The list of a node that is behind for a moment: two scripts that have the same key.
        catalogue.Replace([Event("script.doors.empty", "Old"), Event("script.gates.full"), Event("script.doors.empty", "New")]);
        catalogue.Find("script.doors.empty")!.Title.ShouldBe("New");
        changes.ShouldBe(2);
        catalogue.Find("script.doors.full").ShouldBeNull();
    }

    [Fact]
    public void EVT_U_050_A_server_nobody_asks_any_more_because_its_devices_are_switched_off_raises_no_event()
    {
        var emitted = Run(Deriver(),
            T.Health(_registry, null, T.Server, Connectivity.Online, minute: 0),
            T.Health(_registry, null, T.Server, Connectivity.Unknown, reason: "devicesDisabled", minute: 1));

        emitted.ShouldHaveSingleItem().Ts.ShouldBe(T.Now, "only that it came online at the start");
    }

    [Fact]
    public void EVT_U_002_Offline_transition_derives_wentOffline_once()
    {
        var deriver = Deriver();
        var emitted = Run(deriver,
            T.Health(_registry, T.Door, null, Connectivity.Online, minute: 0),
            T.Health(_registry, T.Door, null, Connectivity.Offline, reason: "timeout", minute: 1),
            T.Health(_registry, T.Door, null, Connectivity.Offline, reason: "timeout", minute: 2));

        var paths = emitted.Select(e => T.Derived(_registry, e).Path).ToList();
        paths.Count(p => p == "health.wentOffline").ShouldBe(1);
        var offline = emitted.Single(e => T.Derived(_registry, e).Path == "health.wentOffline");
        T.Derived(_registry, offline).Body.Severity.ShouldBe(Severity.Offline);
        T.Derived(_registry, offline).Body.Payload["reason"].AsString().ShouldBe("timeout");
        offline.Dev.ShouldBe(T.Door);
    }

    [Fact]
    public void EVT_U_003_Coming_back_online_derives_cameOnline_with_downtime()
    {
        var deriver = Deriver();
        var emitted = Run(deriver,
            T.Health(_registry, T.Door, null, Connectivity.Offline, minute: 0),
            T.Health(_registry, T.Door, null, Connectivity.Online, minute: 5));

        var online = emitted.Single(e => T.Derived(_registry, e).Path == "health.cameOnline");
        T.Derived(_registry, online).Body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void EVT_U_004_Faults_added_and_removed_derive_raised_and_cleared_per_code()
    {
        var deriver = Deriver();
        var emitted = Run(deriver,
            T.Health(_registry, T.Door, null, Connectivity.Online, ["tamper"], minute: 0),
            T.Health(_registry, T.Door, null, Connectivity.Online, ["tamper", "battery"], minute: 1),
            T.Health(_registry, T.Door, null, Connectivity.Online, ["battery"], minute: 2));

        var faults = emitted.Select(e => T.Derived(_registry, e)).Where(d => d.Path.StartsWith("health.fault", StringComparison.Ordinal))
            .Select(d => (d.Path, d.Body.Payload["fault"].AsString())).ToList();
        faults.ShouldBe([("health.faultRaised", "tamper"), ("health.faultRaised", "battery"), ("health.faultCleared", "tamper")], ignoreOrder: false);
    }

    [Fact]
    public void EVT_U_005_Server_offline_gives_a_single_server_event_and_none_per_device()
    {
        var deriver = Deriver();
        _servers.Unavailable.Add(T.Door);
        var emitted = Run(deriver,
            T.Health(_registry, null, T.Server, Connectivity.Offline, minute: 0),
            T.Health(_registry, T.Door, null, Connectivity.Offline, minute: 0));

        emitted.Count.ShouldBe(1);
        emitted[0].Srv.ShouldBe(T.Server);
        emitted[0].Dev.ShouldBeNull();
    }

    [Fact]
    public void EVT_U_021_Derived_ids_are_deterministic_so_a_replay_does_not_duplicate()
    {
        var record = T.Health(_registry, T.Door, null, Connectivity.Offline);
        var first = Run(Deriver(), record).Single();
        var second = Run(Deriver(), record).Single();
        second.Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task EVT_U_051_All_partitions_at_once_lose_no_event()
    {
        var deriver = Deriver();
        var batches = Enumerable.Range(0, 128_000).Select(_ => DeviceId.New()).GroupBy(d => Partitioning.Of(d))
            .Select(g => (Partition: g.Key, Records: g.Select(d => T.Health(_registry, d, null, Connectivity.Offline)).ToList())).ToList();
        batches.Count.ShouldBe(Partitioning.PartitionCount);
        using var start = new ManualResetEventSlim();

        var workers = batches.Select(b => Task.Run(
            () =>
            {
                List<LogEnvelope> emitted = [];
                start.Wait(TestContext.Current.CancellationToken);
                deriver.Process(b.Partition, b.Records, emitted.Add);
                return emitted.Count;
            },
            TestContext.Current.CancellationToken)).ToList();
        start.Set();

        (await Task.WhenAll(workers)).Sum().ShouldBe(128_000);
    }

    [Fact]
    public void EVT_U_052_After_a_recovery_what_was_before_is_the_state_not_nothing()
    {
        var deriver = Deriver();
        var partition = Partitioning.Of(T.Door);

        // What this node remembers is from before another node had the partition.
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, minute: 0));
        _states.Add(T.Door.Value, Connectivity.Offline, ["tamper"], T.Now.AddMinutes(1), ("health.wentOffline", T.Now.AddMinutes(1)));
        deriver.OnRecoveryCompleted(partition, 10);

        var emitted = Run(deriver,
            T.Health(_registry, T.Door, null, Connectivity.Offline, ["tamper"], reason: "another", minute: 2),
            T.Health(_registry, T.Door, null, Connectivity.Online, minute: 4)).Select(e => T.Derived(_registry, e)).ToList();

        emitted.Select(e => e.Path).ShouldBe(["health.cameOnline", "health.faultCleared"]);
        emitted[0].Body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public void EVT_U_053_A_device_that_was_online_before_the_restart_does_not_come_online_again()
    {
        var deriver = Deriver();
        _states.Add(T.Door.Value, Connectivity.Online, ["tamper"], T.Now);
        deriver.OnRecoveryCompleted(Partitioning.Of(T.Door), 10);

        var emitted = Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, ["tamper", "battery"], minute: 1));

        emitted.Select(e => T.Derived(_registry, e).Body.Payload["fault"].AsString()).ShouldBe(["battery"]);
    }

    [Theory]
    [InlineData(Connectivity.Offline)]
    [InlineData(Connectivity.Unknown)] // as the SNMP connector says it of the devices of an agent that does not answer
    public void EVT_U_054_A_server_that_returns_is_one_event_not_one_for_each_device(Connectivity away)
    {
        var deriver = Deriver();
        var devices = Enumerable.Range(0, 200).Select(_ => DeviceId.New()).ToList();
        Run(deriver, [T.Health(_registry, null, T.Server, Connectivity.Online), .. devices.Select(d => T.Health(_registry, d, null, Connectivity.Online))]);

        _servers.Unavailable.UnionWith(devices);
        var down = Run(deriver, [T.Health(_registry, null, T.Server, Connectivity.Offline, minute: 1), .. devices.Select(d => T.Health(_registry, d, null, away, minute: 1))]);
        _servers.Unavailable.Clear();
        var up = Run(deriver, [T.Health(_registry, null, T.Server, Connectivity.Online, minute: 5), .. devices.Select(d => T.Health(_registry, d, null, Connectivity.Online, minute: 5))]);

        down.ShouldHaveSingleItem().Srv.ShouldBe(T.Server);
        up.ShouldHaveSingleItem().Srv.ShouldBe(T.Server);
        T.Derived(_registry, up[0]).Body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(4));
    }

    [Fact]
    public void EVT_U_055_A_device_told_offline_is_told_back_also_while_its_server_still_counts_as_away()
    {
        var deriver = Deriver();
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online), T.Health(_registry, T.Door, null, Connectivity.Offline, minute: 1));

        // Its server goes too and both return; the partition of the device has not heard of the server yet.
        _servers.Unavailable.Add(T.Door);
        var emitted = Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Unknown, minute: 2), T.Health(_registry, T.Door, null, Connectivity.Online, minute: 6));

        var (path, body) = T.Derived(_registry, emitted.ShouldHaveSingleItem());
        path.ShouldBe("health.cameOnline");
        body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void EVT_U_056_A_device_that_stays_away_when_its_server_is_back_is_told_after_a_minute()
    {
        var deriver = Deriver();
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online));
        _servers.Unavailable.Add(T.Door);
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Offline, reason: "timeout", minute: 1)).ShouldBeEmpty();
        Tick(deriver, 3).ShouldBeEmpty("its server is away too");
        _servers.Unavailable.Clear();
        Tick(deriver, 4).ShouldBeEmpty("it may still return with its server");

        // Saying again that it is offline, for another reason, does not give it more time.
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Offline, reason: "refused", minute: 4)).ShouldBeEmpty();
        var late = Tick(deriver, 5).ShouldHaveSingleItem();
        var (path, body) = T.Derived(_registry, late);
        path.ShouldBe("health.wentOffline");
        body.Payload["reason"].AsString().ShouldBe("refused");
        body.Severity.ShouldBe(Severity.Offline);
        (late.Ts, late.Dev, late.P).ShouldBe((T.Now.AddMinutes(4), T.Door, Partitioning.Of(T.Door)), "from when its server was back");
        Tick(deriver, 9).ShouldBeEmpty("once");

        var back = T.Derived(_registry, Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, minute: 11)).ShouldHaveSingleItem());
        back.Path.ShouldBe("health.cameOnline");
        back.Body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void EVT_U_057_An_event_that_a_node_did_not_write_before_it_stopped_is_told_after_the_recovery()
    {
        // The node stopped between the record of the health and the event: the last events say something else than the health.
        var (gone, back, told) = (T.Door, DeviceId.New(), DeviceId.New());
        _states.Add(gone.Value, Connectivity.Offline, [], T.Now.AddMinutes(1), ("health.wentOffline", T.Now.AddMinutes(-9)), ("health.cameOnline", T.Now));
        _states.Add(back.Value, Connectivity.Online, [], T.Now.AddMinutes(1), ("health.cameOnline", T.Now.AddMinutes(-9)), ("health.wentOffline", T.Now));
        _states.Add(told.Value, Connectivity.Offline, [], T.Now.AddMinutes(1), ("health.wentOffline", T.Now.AddMinutes(1)));

        List<LogEnvelope> first = [], second = [];
        foreach (var emitted in new[] { first, second })
        {
            var deriver = Deriver();
            foreach (var partition in new[] { gone, back, told }.Select(Partitioning.Of).Distinct())
            {
                deriver.OnRecoveryCompleted(partition, 10);
                deriver.Tick(partition, T.Now.AddMinutes(2), emitted.Add);
                deriver.Tick(partition, T.Now.AddMinutes(3), emitted.Add);
                deriver.Tick(partition, T.Now.AddMinutes(4), emitted.Add);
            }
        }

        first.Select(e => (e.Dev, T.Derived(_registry, e).Path, e.Ts)).ShouldBe(
            [(gone, "health.wentOffline", T.Now.AddMinutes(1)), (back, "health.cameOnline", T.Now.AddMinutes(1))], ignoreOrder: true);
        T.Derived(_registry, first.Single(e => e.Dev == back)).Body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(1));
        second.Select(e => e.Id).ShouldBe(first.Select(e => e.Id), "a node that stops again at the same place writes the same record");
    }

    [Fact]
    public void EVT_U_058_Nothing_is_told_of_a_device_whose_connection_was_stopped_or_deleted_meanwhile()
    {
        var deriver = Deriver();
        _servers.Unavailable.Add(T.Door);
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Offline));

        // Stopped: the server stays away for good.
        Tick(deriver, 1).ShouldBeEmpty();
        Tick(deriver, 600).ShouldBeEmpty();

        // Deleted: its state is gone.
        _servers.Gone.Add(T.Door.Value);
        Tick(deriver, 601).ShouldBeEmpty();
        Tick(deriver, 609).ShouldBeEmpty();
    }

    [Fact]
    public void EVT_U_059_Unknown_reported_just_before_the_server_counts_as_away_returns_without_a_word()
    {
        var deriver = Deriver();
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online), T.Health(_registry, T.Door, null, Connectivity.Unknown, minute: 1)).Count.ShouldBe(1);
        _servers.Unavailable.Add(T.Door);
        Tick(deriver, 2).ShouldBeEmpty();
        _servers.Unavailable.Clear();

        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, minute: 3)).ShouldBeEmpty();
    }

    [Fact]
    public void EVT_U_060_Faults_that_change_while_the_server_is_away_are_told_when_it_is_back()
    {
        var deriver = Deriver();
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, ["tamper", "batteryLow"]));
        _servers.Unavailable.Add(T.Door);
        Run(deriver,
            T.Health(_registry, T.Door, null, Connectivity.Online, ["batteryLow", "powerFail", "commFail"], minute: 1),
            T.Health(_registry, T.Door, null, Connectivity.Online, ["batteryLow", "powerFail"], minute: 2)).ShouldBeEmpty();
        Tick(deriver, 3).ShouldBeEmpty();
        _servers.Unavailable.Clear();
        Tick(deriver, 4).ShouldBeEmpty();

        var late = Tick(deriver, 5);
        late.Select(e => T.Derived(_registry, e)).Select(e => (e.Path, e.Body.Payload["fault"].AsString(), e.Body.Severity)).ShouldBe(
            [("health.faultRaised", "powerFail", Severity.Fault), ("health.faultCleared", "tamper", Severity.Normal)], "what came and went meanwhile stays silent");
        late.ShouldAllBe(e => e.Ts == T.Now.AddMinutes(4));
        Tick(deriver, 9).ShouldBeEmpty("once");

        // The same again in the next outage is another event.
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, ["batteryLow"], minute: 10)).Count.ShouldBe(1);
        _servers.Unavailable.Add(T.Door);
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, ["batteryLow", "powerFail"], minute: 11)).ShouldBeEmpty();
        _servers.Unavailable.Clear();
        Tick(deriver, 12).ShouldBeEmpty();
        Tick(deriver, 13).ShouldHaveSingleItem().Id.ShouldNotBe(late[0].Id);
    }

    [Fact]
    public void EVT_U_061_A_fault_of_the_outage_is_told_by_the_first_word_of_the_device_after_it()
    {
        var deriver = Deriver();
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, ["tamper"]));
        _servers.Unavailable.Add(T.Door);
        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Unknown, [], minute: 1)).ShouldBeEmpty();
        _servers.Unavailable.Clear();

        Run(deriver, T.Health(_registry, T.Door, null, Connectivity.Online, ["tamper", "powerFail"], minute: 2)).Select(e => T.Derived(_registry, e))
            .Select(e => (e.Path, e.Body.Payload["fault"].AsString())).ShouldBe([("health.faultRaised", "powerFail")], "the tamper was told and is still there");
        Tick(deriver, 9).ShouldBeEmpty();
    }

    [Fact]
    public void EVT_U_062_A_partition_that_moves_while_the_server_is_away_takes_along_what_was_told()
    {
        // Another node had the partition: this one knows only the state. One device went with its server, the other was told offline before.
        var (hidden, told) = (T.Door, DeviceId.New());
        _states.Add(hidden.Value, Connectivity.Offline, [], T.Now, ("health.cameOnline", T.Now.AddMinutes(-9)));
        _states.Add(told.Value, Connectivity.Unknown, [], T.Now, ("health.cameOnline", T.Now.AddMinutes(-9)), ("health.wentOffline", T.Now.AddMinutes(-5)));
        _servers.Unavailable.UnionWith([hidden, told]);
        var deriver = Deriver();
        foreach (var partition in new[] { hidden, told }.Select(Partitioning.Of).Distinct())
        {
            deriver.OnRecoveryCompleted(partition, 10);
            deriver.Tick(partition, T.Now.AddMinutes(1), _ => throw new InvalidOperationException("Nothing to tell."));
        }

        _servers.Unavailable.Clear();
        var emitted = Run(deriver, T.Health(_registry, hidden, null, Connectivity.Online, minute: 5), T.Health(_registry, told, null, Connectivity.Online, minute: 5));

        emitted.ShouldHaveSingleItem().Dev.ShouldBe(told);
        T.Derived(_registry, emitted[0]).Body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EVT_U_066_A_server_that_returns_right_after_a_recovery_brings_its_devices_back_without_a_word(bool tick)
    {
        // All are unknown in the state that was read back; the server of the last one was there.
        var (hidden, told, itself) = (T.Door, DeviceId.New(), DeviceId.New());
        _states.Add(hidden.Value, Connectivity.Unknown, [], T.Now, ("health.cameOnline", T.Now.AddMinutes(-9)));
        _states.Add(told.Value, Connectivity.Unknown, [], T.Now, ("health.cameOnline", T.Now.AddMinutes(-9)), ("health.wentOffline", T.Now.AddMinutes(-5)));
        _states.Add(itself.Value, Connectivity.Unknown, [], T.Now, ("health.cameOnline", T.Now.AddMinutes(-9)));
        _states.ServerAway.UnionWith([hidden.Value, told.Value]);
        _servers.Unavailable.UnionWith([hidden, told]);
        var deriver = Deriver();
        foreach (var partition in new[] { hidden, told, itself }.Select(Partitioning.Of).Distinct())
        {
            deriver.OnRecoveryCompleted(partition, 10);
            if (tick)
            {
                deriver.Tick(partition, T.Now.AddMinutes(1), _ => throw new InvalidOperationException("Nothing to tell."));
            }
        }

        _servers.Unavailable.Clear();
        var emitted = Run(deriver, [.. new[] { hidden, told, itself }.Select(d => T.Health(_registry, d, null, Connectivity.Online, minute: 2))]);

        emitted.Select(e => (e.Dev, T.Derived(_registry, e).Path)).ShouldBe([(told, "health.cameOnline"), (itself, "health.cameOnline")]);
        T.Derived(_registry, emitted[0]).Body.Payload["downtime"].AsDuration().ShouldBe(TimeSpan.FromMinutes(7));
    }

    private static List<LogEnvelope> Tick(HealthEventDeriver deriver, int minute)
    {
        List<LogEnvelope> emitted = [];
        deriver.Tick(Partitioning.Of(T.Door), T.Now.AddMinutes(minute), emitted.Add);
        return emitted;
    }
}

public sealed class SystemEventTests
{
    private readonly ILogRecordTypeRegistry _registry = T.Registry();
    private readonly RecordingLog _log = new();
    private readonly SystemEventCatalogue _catalogue = new();

    private SystemEventPublisher Publisher() => new(_catalogue, _log, _registry, new TestClock());

    private static SystemEventDefinition Def(string kind, bool deviceBound = false) =>
        new(kind, Severity.Warning, T.TextSchema, $"events.{kind}.title", ["user"], deviceBound);

    [Fact]
    public void EVT_U_030_Events_declared_by_a_module_are_in_the_catalogue_from_its_creation()
    {
        var services = new ServiceCollection();
        services.AddWatchpointEvents(Path.GetTempPath());
        services.AddSystemEvents(SystemEventDefinition.Create("module.happened", Severity.Fault, ["user"], ("user", "string"), ("count", "integer")));
        using var provider = services.BuildServiceProvider();

        var definition = provider.GetRequiredService<ISystemEventCatalogue>().Find("module.happened").ShouldNotBeNull();

        definition.Severity.ShouldBe(Severity.Fault);
        definition.TitleKey.ShouldBe("events.module.happened.title");
        definition.PersonalDataFields.ShouldBe(["user"]);
        definition.DeviceBound.ShouldBeFalse();
        definition.Payload.Validate(JsonSerializer.SerializeToElement(new { user = "ana", count = "many" })).ShouldHaveSingleItem().Path.ShouldBe("/count");
    }

    [Fact]
    public async Task EVT_U_032_An_event_declares_the_payload_fields_that_name_its_subject()
    {
        var definition = SystemEventDefinition.Create("module.happened", Severity.Fault, [], ("disk", "string"), ("free", "integer"));
        definition.SubjectFields.ShouldBeEmpty();
        definition.About("disk").SubjectFields.ShouldBe(["disk"]);
        Should.Throw<ArgumentException>(() => definition.About("disc")).Message.ShouldContain("disc");

        // Every built-in event that needs one has a subject, and the identity sink, which completes the definitions, keeps it.
        var catalogue = new SystemEventCatalogue();
        InitialCatalogue.Register(catalogue);
        catalogue.All.ShouldAllBe(d => d.SubjectFields.Count > 0);
        var sink = new IdentitySystemEventSink(catalogue, new SystemEventPublisher(catalogue, new RecordingLog(), T.Registry(), new TestClock()));
        await sink.PublishAsync(
            new Watchpoint.Identity.Contracts.IdentitySystemEvent(
                "identity.accountLocked", Watchpoint.Identity.Contracts.IdentitySystemEventSeverity.Warning,
                new Dictionary<string, string?> { ["userId"] = "u1", ["until"] = "2026-12-24T10:00:00Z" }, T.Now),
            CancellationToken.None);
        catalogue.Find("identity.accountLocked")!.Payload.RawElement.GetProperty("properties").TryGetProperty("until", out _).ShouldBeTrue("the sink completed it");
        catalogue.Find("identity.accountLocked")!.SubjectFields.ShouldContain("userId");
    }

    [Fact]
    public async Task EVT_U_006_Registration_and_publishing_goes_to_WP_SYS_or_the_device_partition()
    {
        _catalogue.Register(Def("identity.signInFailed"));
        _catalogue.Register(Def("door.tamper", deviceBound: true));
        var payload = new Dictionary<string, WpValue> { ["user"] = WpValue.String("ana") };

        await Publisher().PublishAsync("identity.signInFailed", payload, null, RecordOrigin.System, CancellationToken.None);
        await Publisher().PublishAsync("door.tamper", payload, T.Door.Value, RecordOrigin.System, CancellationToken.None);

        _catalogue.All.Select(d => d.Kind).ShouldBe(["door.tamper", "identity.signInFailed"]);
        _log.Global.Single().Stream.ShouldBe(LogStream.Sys);
        _log.Device.Single().Dev.ShouldBe(T.Door);
        _log.Device.Single().P.ShouldBe(Partitioning.Of(T.Door));
        var body = _registry.DeserializeBody<SysEventBody>(HistoryRecordKinds.SysEvent, _log.Global.Single().Record.Body);
        body.PersonalFields.ShouldBe(["user"]);
        body.Severity.ShouldBe(Severity.Warning);
    }

    [Fact]
    public async Task EVT_U_031_An_event_keeps_the_record_id_its_publisher_chose()
    {
        _catalogue.Register(Def("identity.signInFailed"));
        _catalogue.Register(Def("door.tamper", deviceBound: true));
        var payload = new Dictionary<string, WpValue> { ["user"] = WpValue.String("ana") };
        var id = Guid.NewGuid();

        // The record id is the deduplication key of the log: published twice under it, the event is stored once.
        await Publisher().PublishAsync(id, "identity.signInFailed", payload, null, RecordOrigin.System, CancellationToken.None);
        await Publisher().PublishAsync(id, "door.tamper", payload, T.Door.Value, RecordOrigin.System, CancellationToken.None);
        await Publisher().PublishAsync("identity.signInFailed", payload, null, RecordOrigin.System, CancellationToken.None);

        _log.Global.Select(r => r.Record.Id == id).ShouldBe([true, false]);
        _log.Device.ShouldHaveSingleItem().Id.ShouldBe(id);
    }

    [Fact]
    public async Task EVT_U_007_Unknown_kind_throws_ArgumentException()
    {
        await Should.ThrowAsync<ArgumentException>(async () =>
            await Publisher().PublishAsync("nope.unknown", new Dictionary<string, WpValue>(), null, RecordOrigin.System, CancellationToken.None));
        _log.Global.ShouldBeEmpty();
    }

    [Fact]
    public async Task EVT_U_008_Payload_is_validated_against_the_definition()
    {
        _catalogue.Register(Def("identity.signInFailed"));
        await Should.ThrowAsync<ArgumentException>(async () =>
            await Publisher().PublishAsync("identity.signInFailed", new Dictionary<string, WpValue>(), null, RecordOrigin.System, CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(async () =>
            await Publisher().PublishAsync(
                "identity.signInFailed", new Dictionary<string, WpValue> { ["user"] = WpValue.String("a"), ["extra"] = WpValue.Int(1) }, null, RecordOrigin.System, CancellationToken.None));
    }

    [Fact]
    public void EVT_U_022_Initial_catalogue_registers_the_m2_kinds()
    {
        InitialCatalogue.Register(_catalogue);
        _catalogue.Find("identity.accountLocked")!.Severity.ShouldBe(Severity.Warning);
        _catalogue.Find("pipeline.flooding").ShouldNotBeNull();
        _catalogue.Find("host.childProcessFailed")!.Severity.ShouldBe(Severity.Fault);
        _catalogue.Find("integrations.hostCrashLoop")!.Severity.ShouldBe(Severity.Fault);
    }

    [Fact]
    public void EVT_U_020_Event_types_lists_device_and_system_definitions()
    {
        InitialCatalogue.Register(_catalogue);
        var catalog = new FakeCatalog();
        catalog.Types[T.DoorType] = T.Type("credential.rejected");

        var list = new EventTypeLister(catalog, _catalogue).List();

        list.ShouldContain(i => i.Kind == "credential.rejected" && i.Source == "device" && i.Severity == "warning"
            && i.TitleKey == "capabilities.credential.events.rejected.title" && i.TypeId == "ac.door");
        list.ShouldContain(i => i.Kind == "identity.signedIn" && i.Source == "system" && i.TitleKey == "events.identity.signedIn.title");
    }
}

public sealed class JournalTests
{
    private readonly FakeHistory _history = new();
    private readonly RecordingLog _log = new();
    private readonly ILogRecordTypeRegistry _registry = T.Registry();
    private readonly TestClock _clock = new();

    private EventJournal Journal() => new(_history, new OperatorNotes(_log, _registry, _clock));

    private static EventQuery Query(DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        new(from ?? T.Now.AddDays(-1), to ?? T.Now.AddDays(1)) { CanViewSystemEvents = true, PersonalDataOf = new FakeScope(true) };

    [Fact]
    public async Task EVT_U_009_Operator_note_goes_to_the_device_partition_or_to_WP_SYS()
    {
        var author = TestIds.User(9);
        var withDevice = await Journal().AddOperatorNoteAsync(new OperatorNoteRequest(author, "checked the lock", T.Door, T.Floor), CancellationToken.None);
        var without = await Journal().AddOperatorNoteAsync(new OperatorNoteRequest(author, "site walk done", null, null), CancellationToken.None);

        withDevice.IsSuccess.ShouldBeTrue();
        without.IsSuccess.ShouldBeTrue();
        _log.Device.Single().Dev.ShouldBe(T.Door);
        _log.Device.Single().Origin.Id.ShouldBe(author.Value);
        _log.Global.Single().Stream.ShouldBe(LogStream.Sys);
        var body = _registry.DeserializeBody<OperatorNoteBody>(HistoryRecordKinds.OperatorNote, _log.Device.Single().Body);
        body.Text.ShouldBe("checked the lock");
        body.Location.ShouldBe(T.Floor.Value);
    }

    [Fact]
    public async Task EVT_U_010_Note_length_is_limited_to_2000()
    {
        var ok = await Journal().AddOperatorNoteAsync(new OperatorNoteRequest(TestIds.User(1), new string('x', 2000), null, null), CancellationToken.None);
        var tooLong = await Journal().AddOperatorNoteAsync(new OperatorNoteRequest(TestIds.User(1), new string('x', 2001), null, null), CancellationToken.None);
        var empty = await Journal().AddOperatorNoteAsync(new OperatorNoteRequest(TestIds.User(1), "  ", null, null), CancellationToken.None);

        ok.IsSuccess.ShouldBeTrue();
        tooLong.Error.Code.Value.ShouldBe(EventErrors.NoteTooLongCode);
        empty.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task EVT_U_011_Query_range_is_limited_to_31_days()
    {
        var ok = await Journal().QueryAsync(Query(T.Now, T.Now.AddDays(31)), new PageRequest(), CancellationToken.None);
        var tooLarge = await Journal().QueryAsync(Query(T.Now, T.Now.AddDays(31).AddSeconds(1)), new PageRequest(), CancellationToken.None);

        ok.IsSuccess.ShouldBeTrue();
        tooLarge.Error.Code.Value.ShouldBe(EventErrors.RangeTooLargeCode);
        _history.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task EVT_U_012_Query_filters_map_to_the_history_query()
    {
        var q = Query() with
        {
            Categories = [EventCategory.Device, EventCategory.Operator], Kinds = ["doorPosition.*"], MinSeverity = Severity.Warning,
            LocationsSubtree = [T.Floor], Servers = [T.Server], Entities = [T.Door.Value], Text = "forced", IncludeAlarmActivity = true, Descending = false,
        };

        await Journal().QueryAsync(q, new PageRequest(), CancellationToken.None);

        var mapped = _history.LastQuery!;
        mapped.Categories.ShouldBe([EventCategory.Device, EventCategory.Operator]);
        mapped.Kinds.ShouldBe(["doorPosition.*"]);
        mapped.MinSeverity.ShouldBe(Severity.Warning);
        mapped.LocationsSubtree.ShouldBe([T.Floor]);
        mapped.Servers.ShouldBe([T.Server]);
        mapped.Entities.ShouldBe([T.Door.Value]);
        mapped.Text.ShouldBe("forced");
        mapped.IncludeAlarmActivity.ShouldBeTrue();
        mapped.IncludeCommandActivity.ShouldBeFalse();
        mapped.Descending.ShouldBeFalse();
    }

    [Fact]
    public async Task EVT_U_013_Scope_filtering_and_system_events_require_permission()
    {
        _history.Events.Add(T.Row("doorPosition.forced"));
        _history.Events.Add(T.Row("identity.accountLocked", EventCategory.System, source: false));

        var scoped = Query() with { Scope = new FakeScope(false, T.Door), CanViewSystemEvents = false };
        var result = await Journal().QueryAsync(scoped, new PageRequest(), CancellationToken.None);
        var admin = await Journal().QueryAsync(Query(), new PageRequest(), CancellationToken.None);

        _history.Calls.ShouldBe(2);
        result.Value.Items.Select(e => e.Kind).ShouldBe(["doorPosition.forced"]);
        admin.Value.Items.Select(e => e.Kind).ShouldBe(["doorPosition.forced", "identity.accountLocked"]);
        EventJournal.Map(scoped).Scope!.VisibleDevices.ShouldBe([T.Door]);
        EventJournal.Map(scoped).Categories!.ShouldNotContain(EventCategory.System);
    }

    [Fact]
    public void EVT_U_014_Personal_data_is_masked_without_permission_and_visible_with_it()
    {
        var e = JournalProjector.Project(T.Row("credential.rejected", payload: """{"reason":{"k":"str","v":"expired"}}""", personal: """{"name":{"k":"str","v":"Ana"}}"""));

        e.PersonalDataFields.ShouldBe(["name"]);
        var masked = PersonalDataMasker.Apply(e, personalDataOf: null);
        masked.Masked.ShouldBeTrue();
        masked.Payload["name"].AsString().ShouldBe("•••");
        masked.Payload["reason"].AsString().ShouldBe("expired");
        var visible = PersonalDataMasker.Apply(e, personalDataOf: new FakeScope(true));
        visible.Masked.ShouldBeFalse();
        visible.Payload["name"].AsString().ShouldBe("Ana");
    }

    [Fact]
    public void EVT_U_042_A_title_argument_named_as_a_personal_field_is_masked_too()
    {
        var row = JournalProjector.Project(T.Row("credential.rejected", personal: """{"name":{"k":"str","v":"Ana"}}"""));
        var e = row with { Title = Message.Of("events.x.title", ("name", "Ana"), ("device", "Main door")) };

        var masked = PersonalDataMasker.Apply(e, personalDataOf: null);

        masked.Title.Args["name"].ShouldBe("•••");
        masked.Title.Args["device"].ShouldBe("Main door");
        PersonalDataMasker.Apply(e, personalDataOf: new FakeScope(true)).Title.Args["name"].ShouldBe("Ana");
    }

    [Fact]
    public async Task EVT_U_015_Person_filter_requires_personal_data_permission()
    {
        var denied = await Journal().QueryAsync(Query() with { PersonRef = "holder-1", PersonalDataOf = null }, new PageRequest(), CancellationToken.None);
        var allowed = await Journal().QueryAsync(Query() with { PersonRef = "holder-1" }, new PageRequest(), CancellationToken.None);

        denied.Error.Kind.ShouldBe(Watchpoint.Kernel.Results.ErrorKind.Forbidden);
        _history.Calls.ShouldBe(1);
        allowed.IsSuccess.ShouldBeTrue();
        _history.LastQuery!.PersonRef.ShouldBe("holder-1");
    }

    [Fact]
    public async Task EVT_U_018_Alarm_and_command_activity_is_included_only_when_requested()
    {
        await Journal().QueryAsync(Query(), new PageRequest(), CancellationToken.None);
        _history.LastQuery!.IncludeAlarmActivity.ShouldBeFalse();
        _history.LastQuery.IncludeCommandActivity.ShouldBeFalse();

        await Journal().QueryAsync(Query() with { IncludeCommandActivity = true }, new PageRequest(), CancellationToken.None);
        _history.LastQuery.IncludeCommandActivity.ShouldBeTrue();

        var topic = new EventsTopic(Journal(), _clock);
        using var plain = topic.Subscribe(new EventFilter());
        using var alarms = topic.Subscribe(new EventFilter(IncludeAlarmActivity: true));
        topic.Publish(T.Event("alarm.raised", EventCategory.Alarm, source: T.Source())).ShouldBe(1);
        alarms.Channel.Reader.Count.ShouldBe(1);
        plain.Channel.Reader.Count.ShouldBe(0);
    }

    [Fact]
    public async Task EVT_U_023_Get_finds_an_event_by_its_version_7_id_and_reports_not_found_otherwise()
    {
        var row = T.Row();
        _history.Events.Add(row);
        (await Journal().GetAsync(row.Id, null, CancellationToken.None)).Value.Id.ShouldBe(row.Id);
        (await Journal().GetAsync(Guid.CreateVersion7(T.Now), null, CancellationToken.None)).Error.Code.Value.ShouldBe(EventErrors.NotFoundCode);
        (await Journal().GetAsync(Guid.NewGuid(), null, CancellationToken.None)).Error.Code.Value.ShouldBe(EventErrors.NotFoundCode);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(7, true)]
    [InlineData(30, true)]
    [InlineData(32, false)]
    public async Task EVT_U_071_Get_finds_an_event_with_an_id_of_the_source_time_up_to_a_month_after_it(int daysLater, bool found)
    {
        // As the sink makes them: a UUID v8 with the time of the device, which the node may have received later.
        var row = T.Row() with { Id = KeyedId(T.Now.AddDays(-daysLater)) };
        _history.Events.Add(row);

        var result = await Journal().GetAsync(row.Id, null, CancellationToken.None);

        result.IsSuccess.ShouldBe(found);
        if (!found)
        {
            result.Error.Code.Value.ShouldBe(EventErrors.NotFoundCode);
        }

        _history.LastQuery!.Id.ShouldBe(row.Id);
        (_history.LastQuery.To - _history.LastQuery.From).ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(EventJournalLimits.MaxQueryDays), "no query goes through the whole history");
        (await Journal().GetAsync(KeyedId(T.Now), null, CancellationToken.None)).Error.Code.Value.ShouldBe(EventErrors.NotFoundCode);

        static Guid KeyedId(DateTimeOffset time)
        {
            var bytes = Guid.CreateVersion7(time).ToByteArray(bigEndian: true);
            bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
            return new Guid(bytes, bigEndian: true);
        }
    }

    [Fact]
    public void EVT_U_019_Title_carries_key_and_arguments_for_the_ui_to_format_with_bidi_isolation()
    {
        var row = T.Row() with { TitleArgs = System.Text.Json.JsonDocument.Parse("""{"device":{"k":"str","v":"باب رئيسي"}}""").RootElement };
        var e = JournalProjector.Project(row);

        e.Title.Key.ShouldBe("capabilities.doorPosition.events.forced.title");
        e.Title.Args["device"].ShouldBe("باب رئيسي");
    }

    [Fact]
    public void EVT_U_016_Live_matching_by_kind_prefix_and_location_subtree()
    {
        var inFloor = T.Event("doorPosition.forced", source: T.Source());
        var elsewhere = T.Event("doorPosition.forced", source: T.Source() with { LocationId = TestIds.Location(500), LocationPath = [TestIds.Location(500)] });

        new EventFilter(Kinds: ["doorPosition.*"]).Matches(inFloor).ShouldBeTrue();
        new EventFilter(Kinds: ["doorPosition.forced"]).Matches(inFloor).ShouldBeTrue();
        new EventFilter(Kinds: ["credential.*"]).Matches(inFloor).ShouldBeFalse();
        new EventFilter(LocationsSubtree: [T.Root]).Matches(inFloor).ShouldBeTrue();
        new EventFilter(LocationsSubtree: [T.Root]).Matches(elsewhere).ShouldBeFalse();
        new EventFilter(MinSeverity: Severity.Fault).Matches(inFloor).ShouldBeFalse();
        new EventFilter(IncludeHealth: false).Matches(T.Event("health.wentOffline", EventCategory.Health, source: T.Source())).ShouldBeFalse();
    }

    [Fact]
    public async Task EVT_U_017_Live_snapshot_is_the_last_200_from_history_then_deltas()
    {
        for (var i = 0; i < 250; i++)
        {
            _history.Events.Add(T.Row(time: T.Now.AddSeconds(-i)));
        }

        var topic = new EventsTopic(Journal(), _clock);
        using var subscription = topic.Subscribe(new EventFilter());
        var snapshot = await topic.SnapshotAsync(subscription, Query(), CancellationToken.None);

        snapshot.Value.Count.ShouldBe(200);
        _history.LastQuery!.Descending.ShouldBeTrue();
        topic.Publish(T.Event(source: T.Source()));
        subscription.Channel.Reader.Count.ShouldBe(1);
    }

    [Fact]
    public async Task EVT_U_043_The_live_feed_of_the_system_stream_goes_on_where_it_stopped()
    {
        var registry = T.Registry();
        var topic = new EventsTopic(Journal(), _clock);
        using var subscription = topic.Subscribe(new EventFilter());
        var stream = new FollowedStream();
        using var feeder = new SystemStreamFeeder(
            stream, registry, new RecordProjector(registry, new FakeSources(), new PersonalData(new FakeCatalog())), topic, _clock, NullLogger<SystemStreamFeeder>.Instance);
        await feeder.StartAsync(TestContext.Current.CancellationToken);

        // It starts at the end of the stream.
        stream.Send(40);
        var first = Record(registry, 41, "a");
        stream.Send(41, first);
        await Shown(first);

        // A record that cannot be projected holds nothing back.
        var broken = first with { Sequence = 42, Envelope = first.Envelope with { Id = Guid.CreateVersion7(), Body = JsonDocument.Parse("[]").RootElement } };
        var second = Record(registry, 43, "b");
        stream.Send(43, broken, second);
        await Shown(second);

        // The log does not answer: the feed goes on after the last batch, with nothing twice.
        stream.Fail();
        await Eventually.UntilAsync(
            () =>
            {
                _clock.Advance(SystemStreamFeeder.RetryDelay);
                return stream.Froms.Count == 2;
            },
            because: "the feed follows again",
            ct: TestContext.Current.CancellationToken);
        var third = Record(registry, 44, "c");
        stream.Send(44, third);
        await Shown(third);
        stream.Froms.ShouldBe([null, 44]);
        await feeder.StopAsync(TestContext.Current.CancellationToken);

        async Task Shown(LogRecord record) => (await subscription.Channel.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TestTimeouts.Default, TestContext.Current.CancellationToken)).Id.ShouldBe(record.Envelope.Id);
    }

    private static LogRecord Record(ILogRecordTypeRegistry registry, long sequence, string user) => new(sequence, new LogEnvelope(
        Guid.CreateVersion7(), HistoryRecordKinds.SysEvent, T.Now, null, 0, null, null, RecordOrigin.System, RecordCorrelation.None,
        registry.SerializeBody(HistoryRecordKinds.SysEvent, new SysEventBody("test.live", new Dictionary<string, WpValue> { ["user"] = WpValue.String(user) }))));

    /// <summary>A system stream whose batches the test sends.</summary>
    private sealed class FollowedStream : ILogConsumerFactory
    {
        private Channel<LogFollowerBatch> _batches = Channel.CreateUnbounded<LogFollowerBatch>();

        public ConcurrentQueue<long?> Froms { get; } = [];

        public void Send(long position, params LogRecord[] records) => _batches.Writer.TryWrite(new LogFollowerBatch(records, position)).ShouldBeTrue();

        public void Fail()
        {
            var failed = Interlocked.Exchange(ref _batches, Channel.CreateUnbounded<LogFollowerBatch>());
            failed.Writer.Complete(new InvalidOperationException("The log does not answer."));
        }

        public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(
            LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Froms.Enqueue(fromSequence);
            await foreach (var batch in Volatile.Read(ref _batches).Reader.ReadAllAsync(ct))
            {
                yield return batch;
            }
        }

        public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();
    }
}

public sealed class ExportTests
{
    /// <summary>The standard library's translations, as the type catalogue serves them.</summary>
    private sealed class TypeTexts : ITypeResources
    {
        public ReadOnlyMemory<byte> GetTranslationBundle(string culture, out string etag)
        {
            etag = culture;
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (!Directory.Exists(Path.Combine(directory.FullName, "types", "i18n")))
            {
                directory = directory.Parent!;
            }

            return File.ReadAllBytes(Path.Combine(directory.FullName, "types", "i18n", culture + ".json"));
        }

        public Result<ReadOnlyMemory<byte>> GetSymbol(string symbolId, OverallState state) => throw new NotSupportedException();
    }

    private readonly FakeHistory _history = new();

    private EventExporter Exporter() => new(new EventJournal(_history, new OperatorNotes(new RecordingLog(), T.Registry(), new TestClock())), new TypeTexts());

    [Fact]
    public async Task EVT_U_024_Csv_export_masks_personal_data_and_neutralises_formulas()
    {
        _history.Events.Add(T.Row("credential.rejected", payload: """{"reason":{"k":"str","v":"=1+1"}}""", personal: """{"name":{"k":"str","v":"Ana"}}"""));
        var query = new EventQuery(T.Now.AddDays(-1), T.Now.AddDays(1)) { CanViewSystemEvents = true, PersonalDataOf = null };
        using var stream = new MemoryStream();

        var rows = await Exporter().ExportAsync(query, ExportFormat.Csv, stream, "en", CancellationToken.None);

        rows.Value.ShouldBe(1);
        var text = Encoding.UTF8.GetString(stream.ToArray());
        text.ShouldContain("•••");
        text.ShouldNotContain("Ana");
        text.ShouldContain("reason==1+1");
        Watchpoint.Kernel.Text.CsvText.Field("=1+1").ShouldBe("'=1+1");
        text.ShouldStartWith("﻿Time (UTC)");
    }

    [Theory]
    [InlineData("en", "Sign-in failed", "Access denied (•••)")]
    [InlineData("fr", "Échec de connexion", "Accès refusé (•••)")]
    public async Task EVT_U_041_Export_titles_are_in_the_language_of_the_exporter_with_the_key_beside_them(string language, string system, string device)
    {
        _history.Events.Add(T.Row("identity.signInFailed") with { TitleKey = "events.identity.signInFailed.title" });
        // `reason` is not in the title arguments (as for a personal field): it comes from the payload, masked or not.
        _history.Events.Add(T.Row("accessEvents.denied", personal: """{"reason":{"k":"str","v":"Ana"}}""") with { TitleKey = "capabilities.accessEvents.events.denied.title" });
        var query = new EventQuery(T.Now.AddDays(-1), T.Now.AddDays(1)) { CanViewSystemEvents = true, PersonalDataOf = null };
        using var stream = new MemoryStream();

        (await Exporter().ExportAsync(query, ExportFormat.Csv, stream, language, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        var text = Encoding.UTF8.GetString(stream.ToArray());
        text.ShouldContain(",Title,Title key,");
        text.ShouldContain($",{system},events.identity.signInFailed.title,");
        text.ShouldContain($",{device},capabilities.accessEvents.events.denied.title,");
        text.ShouldNotContain("Ana");
    }

    [Theory]
    [InlineData("en", "doorMode.modeChanged", "{}", "Door mode changed")]
    [InlineData("fr", "doorMode.modeChanged", "{}", "Mode de la porte changé")]
    [InlineData("en", "doorMode.modeChanged", """{"to":{"k":"str","v":"locked"}}""", "Door mode changed to locked")]
    [InlineData("en", "video.motion", "{}", "Motion")]
    public async Task EVT_U_063_An_exported_title_without_a_value_for_a_field_uses_the_text_that_does_without_it(
        string language, string kind, string payload, string title)
    {
        var key = $"capabilities.{kind.Replace(".", ".events.", StringComparison.Ordinal)}.title";
        _history.Events.Add(T.Row(kind, payload: payload) with { TitleKey = key });
        var query = new EventQuery(T.Now.AddDays(-1), T.Now.AddDays(1)) { CanViewSystemEvents = true, PersonalDataOf = new FakeScope(true) };
        using var stream = new MemoryStream();

        (await Exporter().ExportAsync(query, ExportFormat.Csv, stream, language, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        Encoding.UTF8.GetString(stream.ToArray()).ShouldContain($",{title},{key},");
    }

    [Fact]
    public async Task EVT_U_025_Xlsx_export_can_be_read_back()
    {
        _history.Events.Add(T.Row());
        var query = new EventQuery(T.Now.AddDays(-1), T.Now.AddDays(1)) { CanViewSystemEvents = true, PersonalDataOf = new FakeScope(true) };
        using var stream = new MemoryStream();

        (await Exporter().ExportAsync(query, ExportFormat.Xlsx, stream, "en", CancellationToken.None)).Value.ShouldBe(1);

        stream.Position = 0;
        using var workbook = new ClosedXML.Excel.XLWorkbook(stream);
        var sheet = workbook.Worksheet("Events");
        sheet.Cell(1, 2).GetString().ShouldBe("Kind");
        sheet.Cell(2, 2).GetString().ShouldBe("doorPosition.forced");
    }
}

public sealed class IdentitySinkTests
{
    [Fact]
    public async Task EVT_U_026_Identity_events_are_published_as_system_events_with_the_catalogue_kept_in_step()
    {
        var catalogue = new SystemEventCatalogue();
        InitialCatalogue.Register(catalogue);
        var log = new RecordingLog();
        var sink = new IdentitySystemEventSink(catalogue, new SystemEventPublisher(catalogue, log, T.Registry(), new TestClock()));

        await sink.PublishAsync(
            new Watchpoint.Identity.Contracts.IdentitySystemEvent(
                "identity.signInFailed", Watchpoint.Identity.Contracts.IdentitySystemEventSeverity.Warning,
                new Dictionary<string, string?> { ["login"] = "ana", ["clientKind"] = "web", ["until"] = null }, T.Now),
            CancellationToken.None);
        await sink.PublishAsync(
            new Watchpoint.Identity.Contracts.IdentitySystemEvent(
                "rights.changed", Watchpoint.Identity.Contracts.IdentitySystemEventSeverity.Info, new Dictionary<string, string?> { ["userIds"] = "1,2" }, T.Now),
            CancellationToken.None);

        log.Global.Count.ShouldBe(2);
        catalogue.Find("identity.signInFailed")!.PersonalDataFields.ShouldContain("login");
        catalogue.Find("rights.changed")!.Severity.ShouldBe(Severity.Normal);
    }
}
