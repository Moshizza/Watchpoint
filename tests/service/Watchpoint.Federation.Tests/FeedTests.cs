using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using System.Collections.Concurrent;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.State.Tests.Fakes;
using Watchpoint.Testing.Async;

namespace Watchpoint.Federation.Tests;

/// <summary>How what a child sends reaches the central: in order, without a loss that nobody is told of, and never more than it takes (spec FED §5).</summary>
public sealed partial class FeedTests : IAsyncLifetime
{
    private static readonly FederationFilter _all = new() { Alarms = new(), Events = new(), States = new() };

    /// <summary>A step of the clock for what happens once a minute.</summary>
    private static readonly TimeSpan _pause = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _clock = TestTime.CreateProvider();
    private readonly ChildSamples _samples = new();
    private readonly ChildStates _states = new();
    private readonly FakeRegistryReader _registry = new();
    private readonly List<Connected> _connections = [];
    private readonly ChildLog _log;
    private readonly TestSite _central;
    private readonly TestSite _child;
    private readonly KeptLimit _limit = new();
    private FederationLinkId _link;

    public FeedTests()
    {
        _log = new ChildLog(_clock);
        (_central, _child) = (new TestSite("head-office", _clock), new TestSite("plant", _clock));
        _samples.Data.Rights.Everything("alarms.view", "operate.devices.view", "operate.events.view", "admin.systemEvents.view");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        (await _child.Service.AcceptAsync(text, "a link", _central.Fingerprint, _child.Admin, Ct)).ShouldBeSuccess();
        _link = link.Id;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }

        _states.Dispose();
        await _central.DisposeAsync();
        await _child.DisposeAsync();
    }

    [Fact]
    public async Task FED_U_011_Nothing_is_sent_before_it_is_chosen_and_then_in_the_order_of_the_log_with_its_places()
    {
        var first = _log.Add(_samples.Event("accessEvents.denied"));
        await using var central = Connect();
        _clock.Advance(TimeSpan.FromSeconds(30));
        await Task.Yield();
        central.Batches.ShouldBeEmpty();

        await ChooseAsync(_all);
        await central.ReceivesAsync("log", first);
        var second = _log.Add(_samples.Event("accessEvents.granted"));
        var third = _log.Add(_samples.Raised(500));
        await central.ReceivesAsync("log", third);
        central.Of("log").Where(i => i.Kind is ItemKinds.Event or ItemKinds.Alarm).Select(i => i.Kind).ShouldBe([ItemKinds.Event, ItemKinds.Event, ItemKinds.Alarm]);
        central.Of("log").Where(i => i.Kind == ItemKinds.Event).Select(i => i.Read<EventDocument>().Kind).ShouldBe(["accessEvents.denied", "accessEvents.granted"]);
        second.ShouldBe(first + 1);

        // What is for nobody moves the place on as well.
        _clock.Advance(TimeSpan.FromSeconds(10));
        var nothing = _log.Add(_samples.Notified());
        await central.ReceivesAsync("log", nothing);
    }

    [Fact]
    public async Task FED_U_012_The_central_says_where_to_go_on_and_gets_all_that_it_has_not_stored()
    {
        await ChooseAsync(_all);
        string[] kinds = ["a.one", "a.two", "a.three", "a.four"];
        var places = kinds.Select(k => _log.Add(_samples.Event(k))).ToList();
        Position stored;
        await using (var before = Connect())
        {
            await before.ReceivesAsync("log", places[^1]);
            stored = before.Batches.Last(b => b.Upto.Log == "log").Upto.Clone();
        }

        // It was restored from a backup: the same again, from where it is now.
        stored.Position_ = (ulong)places[1];
        await using var after = Connect(stored);
        await after.ReceivesAsync("log", places[^1]);
        after.Of("log").Where(i => i.Kind == ItemKinds.Event).Select(i => i.Read<EventDocument>().Kind).ShouldBe(["a.three", "a.four"]);
        after.Of("log").ShouldNotContain(i => i.Kind == ItemKinds.Gap);
    }

    [Fact]
    public async Task FED_U_013_A_central_that_stores_nothing_gets_a_few_batches_and_holds_back_only_its_own_log()
    {
        await ChooseAsync(_all with { EventsPerSecond = 5_000 });
        for (var i = 0; i < 500 * (FeedWindow.MaxOpen + 4); i++)
        {
            _samples.Now += TimeSpan.FromMilliseconds(1);
            _log.Add(_samples.Event("a.flood"));
        }

        _log.Add(_samples.SystemEvent("b.calm"), LogStream.Sys);
        await using var central = Connect();
        central.Stores = false;
        await central.ReceivesAsync("sys", 1);
        await SoonAsync(() => central.Batches.Count(b => b.Upto.Log == "log").ShouldBe(FeedWindow.MaxOpen));
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        central.Batches.Count(b => b.Upto.Log == "log").ShouldBe(FeedWindow.MaxOpen);
        central.StoreAll();
        await central.ReceivesAsync("log", 500 * (FeedWindow.MaxOpen + 4));
        central.Of("log").Count(i => i.Kind == ItemKinds.Event).ShouldBe(500 * (FeedWindow.MaxOpen + 4));
    }

    [Fact]
    public async Task FED_U_014_What_the_log_no_longer_has_is_told_and_the_open_alarms_come_anew()
    {
        await ChooseAsync(_all);
        for (var i = 0; i < 10; i++)
        {
            _log.Add(_samples.Event("a.old"));
        }

        var open = _samples.Open();
        _log.DropBefore(8);
        await using var late = Connect(new Position { Log = "log", Incarnation = "1", Position_ = 3 });
        await late.ReceivesAsync("log", 10);
        late.Of("log")[0].Read<GapDocument>().ShouldBe(new GapDocument("log", false, 4));
        late.Of("log").Skip(1).Select(i => i.Kind).ShouldBe([ItemKinds.SetBegin, ItemKinds.Alarm, ItemKinds.SetEnd, ItemKinds.Event, ItemKinds.Event, ItemKinds.Event]);
        late.Of("log").Single(i => i.Kind == ItemKinds.Alarm).Read<AlarmDocument>().Id.ShouldBe(open.Id.Value);

        // Another log in its place, also while the two are connected: its numbers begin again.
        _log.Replace();
        var place = _log.Add(_samples.Event("a.new"));
        await SoonAsync(() => late.Batches.ShouldContain(b => b.Upto.Log == "log" && b.Upto.Incarnation == "2" && b.Upto.Position_ == (ulong)place));
        late.Of("log").Last(i => i.Kind == ItemKinds.Gap).Read<GapDocument>().Replaced.ShouldBeTrue();
    }

    [Fact]
    public async Task FED_U_015_A_record_that_cannot_be_read_or_a_log_that_is_away_stops_nothing_else()
    {
        await ChooseAsync(_all);
        _log.Add(_samples.Broken());
        var place = _log.Add(_samples.Event("a.next"));
        await using var central = Connect();
        await central.ReceivesAsync("log", place);
        central.Of("log").Single(i => i.Kind == ItemKinds.Event).Read<EventDocument>().Kind.ShouldBe("a.next");
    }

    [Fact]
    public async Task FED_U_016_A_new_link_begins_shortly_before_the_end_of_the_log()
    {
        await ChooseAsync(_all);
        for (var i = 0; i < LogFeed.Backlog + 5; i++)
        {
            _log.Add(_samples.Notified());
        }

        var place = _log.Add(_samples.Event("a.newest"));
        await using var central = Connect();
        await central.ReceivesAsync("log", place);
        central.Batches.First(b => b.Upto.Log == "log").Upto.Position_.ShouldBe((ulong)(place - LogFeed.Backlog));
        central.Of("log").ShouldNotContain(i => i.Kind == ItemKinds.Gap);
        central.Of("log").Count(i => i.Kind == ItemKinds.Event).ShouldBe(1);
    }

    [Fact]
    public async Task FED_U_023_Above_the_limit_events_are_counted_by_their_own_second_and_alarms_always_go()
    {
        await ChooseAsync(_all with { EventsPerSecond = 3 });
        for (var second = 0; second < 2; second++)
        {
            for (var i = 0; i < 5; i++)
            {
                _log.Add(_samples.Event("a.flood"));
                _log.Add(_samples.Raised(500));
            }

            _samples.Now += TimeSpan.FromSeconds(1);
        }

        var place = _log.Add(_samples.Event("a.calm"));
        await using var central = Connect();
        await central.ReceivesAsync("log", place);
        central.Of("log").Count(i => i.Kind == ItemKinds.Event).ShouldBe(3 + 3 + 1);
        central.Of("log").Count(i => i.Kind == ItemKinds.Alarm).ShouldBe(10);
        central.Of("log").Where(i => i.Kind == ItemKinds.Skipped).Select(i => i.Read<SkippedDocument>().Events).ShouldBe([2, 2]);
    }

    [Fact]
    public async Task FED_U_024_Every_session_begins_with_all_that_is_now_and_then_sends_what_changes()
    {
        await ChooseAsync(_all);
        _registry.SeedLocation(ChildSamples.Place);
        _registry.CreateDevice(ChildSamples.Device(1));
        _states.Set(_samples.State(1));
        await using var central = Connect();
        await SoonAsync(() => central.Of("now").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(4));
        central.Of("now").Where(i => !i.Kind.StartsWith("set.", StringComparison.Ordinal)).Select(i => i.Kind).ShouldBe([ItemKinds.Location, ItemKinds.Device, ItemKinds.State]);
        central.Batches.Where(b => b.Upto.Log == "now").Select(b => b.Upto.Position_).ShouldBeInOrder();

        // Ten changes at once are not ten states: each look sends the device as it is then. A look can fall between them.
        for (var i = 0; i < 10; i++)
        {
            _states.Set(_samples.State(1, i % 2 == 0 ? OverallState.Normal : OverallState.Alarm));
        }

        await SoonAsync(() => central.Of("now").Last(i => i.Kind == ItemKinds.State).Read<StateDocument>().Overall.ShouldBe(OverallState.Alarm));
        central.Of("now").Count(i => i.Kind == ItemKinds.State).ShouldBeInRange(2, 4);

        // Another name, and one device less: only that.
        _registry.CreateDevice(ChildSamples.Device(2));
        await SoonAsync(() => central.Of("now").Count(i => i.Kind == ItemKinds.Device).ShouldBe(2));
        _registry.DeleteDevice(ChildSamples.Device(2).Id);
        await SoonAsync(() => central.Of("now")[^1].Kind.ShouldBe(ItemKinds.Removed));
        central.Of("now")[^1].Read<RemovedDocument>().Ids.ShouldBe([ChildSamples.Device(2).Id.Value]);
        central.Of("now").Count(i => i.Kind == ItemKinds.Location).ShouldBe(1);
    }

    [Fact]
    public async Task FED_U_025_The_limit_of_states_makes_a_device_wait_and_miss_nothing()
    {
        await ChooseAsync(_all with { StatesPerSecond = 2 });
        for (var i = 1; i <= 7; i++)
        {
            _registry.CreateDevice(ChildSamples.Device(i));
            _states.Set(_samples.State(i));
        }

        await using var central = Connect();
        await SoonAsync(() => central.Of("now").Count(i => i.Kind == ItemKinds.State).ShouldBe(7));
        central.Batches.Where(b => b.Upto.Log == "now").Max(b => b.Items.Count(i => i.Kind == ItemKinds.State)).ShouldBe(2);
        central.Of("now").Where(i => i.Kind == ItemKinds.SetEnd).Select(i => i.Read<SetDocument>().Of).ShouldContain(ItemKinds.State);

        // More changes than can be kept: each device once more, and no new set.
        _states.Overflow(_samples.State(1));
        await SoonAsync(() => central.Of("now").Count(i => i.Kind == ItemKinds.State).ShouldBe(14));
        central.Of("now").Count(i => i.Kind == ItemKinds.SetBegin).ShouldBe(4);
    }

    [Fact]
    public async Task FED_U_026_A_right_or_a_filter_that_changes_counts_at_once_for_all_that_is_sent()
    {
        await ChooseAsync(_all);
        _registry.SeedLocation(ChildSamples.Place);
        _registry.CreateDevice(ChildSamples.Device(1));
        _registry.CreateDevice(ChildSamples.Device(2));
        var open = _samples.Open();
        _log.Add(_samples.Event("a.seen"));
        await using var central = Connect();
        await central.ReceivesAsync("log", 1);
        await SoonAsync(() => central.Of("now").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(4));
        var before = central.Batches.Count;

        _samples.Data.Rights.Only(ChildSamples.Device(2).Id, "alarms.view", "operate.devices.view", "operate.events.view");
        var hidden = _log.Add(_samples.Event("a.hidden"));
        List<Item> After(string log) => [.. central.Batches.Skip(before).Where(b => b.Upto.Log == log).SelectMany(b => b.Items)];
        var changed = _clock.GetUtcNow();
        await SoonAsync(() => After("log").Count.ShouldBe(1));
        After("log")[0].Read<RemovedDocument>().ShouldSatisfyAllConditions(d => d.Of.ShouldBe(ItemKinds.Alarm), d => d.Ids.ShouldBe([open.Id.Value]));
        await SoonAsync(() => After("now").Count.ShouldBe(2));
        (_clock.GetUtcNow() - changed).ShouldBeLessThan(TimeSpan.FromSeconds(20));
        After("now").Select(i => (i.Kind, i.Read<RemovedDocument>().Of)).ShouldBe([(ItemKinds.Removed, ItemKinds.Location), (ItemKinds.Removed, ItemKinds.Device)]);
        After("now")[1].Read<RemovedDocument>().Ids.ShouldBe([ChildSamples.Device(1).Id.Value]);
        await central.ReceivesAsync("log", hidden);
        After("log").ShouldNotContain(i => i.Kind == ItemKinds.Event);

        // Another filter is a new begin.
        await ChooseAsync(_all with { Events = null });
        await SoonAsync(() => After("now").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(4));
        await SoonAsync(() => After("log").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(1));
    }

    [Fact]
    public async Task FED_U_096_What_waits_for_a_slow_central_is_not_sent_when_the_right_to_it_is_taken_away()
    {
        await ChooseAsync(_all);
        await using var central = Connect();
        await SoonAsync(() => central.Of("now").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(4));
        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(1));
        central.Stores = false;
        for (var i = 0; i < 500 * (FeedWindow.MaxOpen + 4); i++)
        {
            _samples.Now += TimeSpan.FromMilliseconds(10);
            _log.Add(_samples.Event("a.flood"));
        }

        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.Event).ShouldBe(500 * FeedWindow.MaxOpen));
        _samples.Data.Rights.Scopes.Clear();
        central.StoreAll();
        await central.ReceivesAsync("log", 500 * (FeedWindow.MaxOpen + 4));
        central.Of("log").Count(i => i.Kind == ItemKinds.Event).ShouldBe(500 * FeedWindow.MaxOpen);
    }

    [Fact]
    public async Task FED_U_095_An_alarm_that_leaves_the_sight_of_the_link_ends_at_the_central_and_one_that_comes_in_is_sent()
    {
        await ChooseAsync(_all with { Alarms = new() { MinPriority = 300, MaxPriority = 600 } });
        var (leaves, enters, hidden) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var central = Connect();
        _log.Add(_samples.Raised(500, leaves));
        _log.Add(_samples.Raised(200, enters));
        _log.Add(_samples.Raised(200, hidden));
        _log.Add(_samples.Raised(100, leaves, "priorityChanged"));
        _log.Add(_samples.Raised(400, enters, "priorityChanged"));
        _log.Add(_samples.Raised(150, hidden, "priorityChanged"));
        var place = _log.Add(_samples.Raised(100, leaves, "acknowledged"));
        await central.ReceivesAsync("log", place);
        var sent = central.Of("log").Where(i => i.Kind is ItemKinds.Alarm or ItemKinds.Removed).ToList();
        sent.Select(i => i.Kind).ShouldBe([ItemKinds.Alarm, ItemKinds.Removed, ItemKinds.Alarm]);
        sent[1].Read<RemovedDocument>().ShouldSatisfyAllConditions(r => r.Of.ShouldBe(ItemKinds.Alarm), r => r.Ids.ShouldBe([leaves]));
        (sent[2].Read<AlarmDocument>().Id, sent[2].Read<AlarmDocument>().Priority).ShouldBe((enters, 400));
        sent.ShouldAllBe(i => !i.Document.ToStringUtf8().Contains(hidden.ToString("D")), "one that was never seen is not named either");

        // The other way out: the filter changes, and the next set is without it.
        await ChooseAsync(_all with { Alarms = new() { MinPriority = 600, MaxPriority = 900 } });
        var again = _log.Add(_samples.Raised(400, enters, "acknowledged"));
        await central.ReceivesAsync("log", again);
        central.Of("log").Count(i => i.Kind == ItemKinds.Alarm).ShouldBe(2);
    }

    [Fact]
    public async Task FED_U_097_What_the_first_set_missed_is_put_right()
    {
        await ChooseAsync(_all);
        await using var central = Connect();
        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(1));
        var late = _samples.Open();
        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.Alarm).ShouldBe(1), _pause);
        central.Of("log")[^1].Read<AlarmDocument>().Id.ShouldBe(late.Id.Value);

        // Gone here, and no record said so.
        _samples.Data.Close(late);
        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.Removed).ShouldBe(1), _pause);
        central.Of("log")[^1].Read<RemovedDocument>().Ids.ShouldBe([late.Id.Value]);
        central.Of("log").Count(i => i.Kind == ItemKinds.SetBegin).ShouldBe(1, "no whole set was needed");
    }

    [Fact]
    public async Task FED_U_098_A_site_to_which_devices_are_added_all_the_time_sends_its_alarms_and_its_states()
    {
        await ChooseAsync(_all with { StatesPerSecond = 2 });
        HashSet<DeviceId> seen = [];
        void Add(int number)
        {
            _registry.CreateDevice(ChildSamples.Device(number));
            _states.Set(_samples.State(number));
            seen = [.. seen, ChildSamples.Device(number).Id];
            foreach (var right in new[] { "alarms.view", "operate.devices.view", "operate.events.view" })
            {
                _samples.Data.Rights.Scopes[right] = seen;
            }
        }

        for (var i = 1; i <= 20; i++)
        {
            Add(i);
        }

        // It was here before, at a place that the link does not see.
        var moved = ChildSamples.Device(1_000);
        _registry.CreateDevice(moved);
        _states.Set(_samples.State(1_000));
        await using var central = Connect();
        var (next, raised, alarm) = (21, default(DateTimeOffset), 0L);
        await SoonAsync(() =>
        {
            Add(next++);
            if (next == 50)
            {
                (raised, alarm) = (_clock.GetUtcNow(), _log.Add(_samples.Raised(500)));
            }

            central.Of("log").Count(i => i.Kind == ItemKinds.Alarm).ShouldBe(1);
        }, TimeSpan.FromSeconds(1));
        (_clock.GetUtcNow() - raised).ShouldBeLessThan(TimeSpan.FromSeconds(20));
        await SoonAsync(() =>
        {
            Add(next++);
            central.Of("now").ShouldContain(i => i.Kind == ItemKinds.SetEnd && i.Read<SetDocument>().Of == ItemKinds.State);
        }, TimeSpan.FromSeconds(1));
        central.Of("now").Count(i => i.Kind == ItemKinds.SetBegin).ShouldBe(4);

        // Who comes into sight comes with its state, also when nothing of it changes.
        seen = [.. seen, moved.Id];
        Add(next);
        await SoonAsync(() => central.Of("now").Where(i => i.Kind == ItemKinds.State).Select(i => i.Id).ShouldContain(moved.Id.Value.ToString("D")), TimeSpan.FromSeconds(1));
        await SoonAsync(() => central.Of("now").Where(i => i.Kind == ItemKinds.State).Select(i => i.Id).Distinct().Count().ShouldBe(next + 1), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task FED_U_099_A_log_that_lost_its_last_records_goes_on_where_it_ends_and_says_so()
    {
        await ChooseAsync(_all);
        for (var i = 0; i < 10; i++)
        {
            _log.Add(_samples.Event("a.old"));
        }

        // The power failed: the last three were sent, and not yet on the disk.
        await using var central = Connect(new Position { Log = "log", Incarnation = "1", Position_ = 13 });
        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(1));
        central.Of("log")[0].Read<GapDocument>().ShouldBe(new GapDocument("log", true, 3));
        central.Batches.Single(b => b.Upto.Log == "log").Upto.Position_.ShouldBe(10ul);
        var place = _log.Add(_samples.Event("a.new"));
        await central.ReceivesAsync("log", place);
        central.Of("log").Single(i => i.Kind == ItemKinds.Event).Read<EventDocument>().Kind.ShouldBe("a.new");
    }

    [Fact]
    public async Task FED_U_100_Nothing_is_too_large_for_a_message()
    {
        await ChooseAsync(_all);
        const int Count = (30 * Feed.MaxIds) + 1;
        for (var i = 1; i <= Count; i++)
        {
            _registry.CreateDevice(ChildSamples.Device(i));
        }

        _log.Add(_samples.Event("a.large", new string('x', Feed.MaxItemBytes)));
        var place = _log.Add(_samples.Event("a.next"));
        await using var central = Connect();
        await central.ReceivesAsync("log", place);
        central.Of("log").Single(i => i.Kind == ItemKinds.Event).Read<EventDocument>().Kind.ShouldBe("a.next");
        await SoonAsync(() => central.Of("now").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(4));
        for (var i = 1; i <= Count; i++)
        {
            _registry.DeleteDevice(ChildSamples.Device(i).Id);
        }

        await SoonAsync(() => central.Of("now").Where(i => i.Kind == ItemKinds.Removed).Sum(i => i.Read<RemovedDocument>().Ids.Count).ShouldBe(Count), TimeSpan.FromSeconds(1));
        central.Of("now").Where(i => i.Kind == ItemKinds.Removed).Max(i => i.Read<RemovedDocument>().Ids.Count).ShouldBe(Feed.MaxIds);

        // What is gone goes in as many messages as it needs.
        central.Batches.Where(b => b.Items.Any(i => i.Kind == ItemKinds.Removed)).Max(b => b.CalculateSize()).ShouldBeLessThan(Feed.MaxBytes + 100_000);
    }

    [Fact]
    public async Task FED_U_107_Alarms_that_all_leave_the_sight_at_once_go_in_as_many_messages_as_they_need()
    {
        const int Count = (30 * Feed.MaxIds) + 1;
        var one = _samples.Open();
        _samples.Data.Open(Enumerable.Range(1, Count - 1).Select(_ => one with { Id = AlarmId.New() }));
        await ChooseAsync(_all);
        await using var central = Connect();
        await SoonAsync(() => central.Of("log").Count(i => i.Kind == ItemKinds.SetEnd).ShouldBe(1));
        _samples.Data.Rights.Priorities = new PriorityRange(1, 100);
        await SoonAsync(() => central.Of("log").Where(i => i.Kind == ItemKinds.Removed).Sum(i => i.Read<RemovedDocument>().Ids.Count).ShouldBe(Count), TimeSpan.FromSeconds(1));
        central.Batches.Where(b => b.Items.Any(i => i.Kind == ItemKinds.Removed)).Max(b => b.CalculateSize()).ShouldBeLessThan(Feed.MaxBytes + 100_000);
    }

    [Fact]
    public async Task FED_U_101_A_batch_that_was_given_up_takes_no_room()
    {
        using var ends = new CancellationTokenSource();
        var session = new LinkSession(_child.Links.Find(_link)!, 1, new Hello(), ends);
        for (var i = 0; i < 64; i++)
        {
            await session.SendAsync(new Envelope(), Ct);
        }

        using var one = new SemaphoreSlim(1, 1);
        var window = new FeedWindow(session, "log", "1", one);
        using var given = new CancellationTokenSource();
        var sending = window.SendAsync(() => (new Batch(), 1), given.Token);
        await given.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => sending);

        var written = session.WriteAsync((_, _) => Task.CompletedTask, CancellationToken.None);
        for (var i = 0; i < FeedWindow.MaxOpen; i++)
        {
            window.SendAsync(() => (new Batch(), 1), Ct).IsCompletedSuccessfully.ShouldBeTrue($"batch {i}");
        }

        window.SendAsync(() => (new Batch(), 1), ends.Token).IsCompleted.ShouldBeFalse();
        await ends.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => written);
    }

    private async Task ChooseAsync(FederationFilter filter) =>
        (await _child.Service.SetFilterAsync(_link, filter, _child.Links.All[0].Version, Result.Success, _child.Admin, Ct)).ShouldBeSuccess();

    private ChildServices Services() => new(_samples.Data.Of(_child.First.Site), _child.Links, _log, _log, _registry, _states, _states, null, _clock, _child.Erasures, _child.LinkAudit, _limit);

    private Connected Connect(params Position[] positions)
    {
        var connection = new Connected(_clock, _child, _link, positions, Services());
        _connections.Add(connection);
        return connection;
    }

    private Task SoonAsync(Action check, TimeSpan? step = null) => Connected.SoonAsync(_clock, check, step);

    /// <summary>A session as the central has it.</summary>
    private sealed class Connected : IAsyncDisposable
    {
        private readonly FakeTimeProvider _clock;
        private readonly CancellationTokenSource _ends = new();
        private readonly ConcurrentQueue<Batch> _batches = new();
        private readonly ChildLink _work;
        private readonly Task _running;
        private readonly Task _writing;

        public Connected(FakeTimeProvider clock, TestSite child, FederationLinkId link, Position[] positions, ChildServices services)
        {
            _clock = clock;
            var session = new LinkSession(child.Links.Find(link)!, 1, new Hello { Positions = { positions } }, _ends);
            _work = new ChildLink(session, services, NullLogger.Instance);
            _writing = session.WriteAsync(async (message, _) =>
            {
                if (message.Batch is { } batch)
                {
                    _batches.Enqueue(batch.Clone());
                    if (Stores)
                    {
                        await StoredAsync(batch);
                    }
                }
            }, CancellationToken.None);
            _running = _work.RunAsync(_ends.Token);
        }

        public bool Stores { get; set; } = true;

        public IReadOnlyList<Batch> Batches => [.. _batches];

        public IReadOnlyList<Item> Of(string log) => [.. _batches.Where(b => b.Upto.Log == log).SelectMany(b => b.Items)];

        public void StoreAll()
        {
            Stores = true;
            foreach (var batch in _batches)
            {
                StoredAsync(batch);
            }
        }

        public Task ReceivesAsync(string log, long place) => SoonAsync(_clock, () => Batches.Where(b => b.Upto.Log == log).Select(b => (long)b.Upto.Position_).LastOrDefault().ShouldBe(place));

        public static Task SoonAsync(FakeTimeProvider clock, Action check, TimeSpan? step = null) => Eventually.UntilAsync(() =>
        {
            clock.Advance(step ?? TimeSpan.FromMilliseconds(500));
            try
            {
                check();
                return Task.FromResult(true);
            }
            catch (ShouldAssertException)
            {
                return Task.FromResult(false);
            }
        }, ct: Ct);

        public async ValueTask DisposeAsync()
        {
            if (!_running.IsCompleted)
            {
                await _ends.CancelAsync();
            }

            await Task.WhenAll(_running, _writing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private Task StoredAsync(Batch batch) => _work.ReceiveAsync(new Envelope { Stored = batch.Upto }, Ct);
    }
}
