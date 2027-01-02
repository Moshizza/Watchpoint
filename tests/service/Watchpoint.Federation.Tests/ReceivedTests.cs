using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Central;
using Watchpoint.Federation.Internal.Child;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Testing.Async;

namespace Watchpoint.Federation.Tests;

/// <summary>What a central keeps of what a child sends (spec FED §5).</summary>
public sealed class ReceivedTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = TestTime.CreateProvider();
    private readonly TestSite _central;
    private readonly TestSite _child;
    private readonly List<CancellationTokenSource> _ends = [];
    private FederationLinkId _link;

    public ReceivedTests() => (_central, _child) = (new TestSite("head-office", _clock), new TestSite("plant", _clock));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        (await _child.Service.AcceptAsync(text, "a link", _central.Fingerprint, _child.Admin, Ct)).ShouldBeSuccess();
        (await _central.Service.ConfirmAsync(link.Id, _child.Fingerprint, _central.Admin, Ct)).ShouldBeSuccess();
        _link = link.Id;
    }

    public async ValueTask DisposeAsync()
    {
        _ends.ForEach(e => e.Dispose());
        await _central.DisposeAsync();
        await _child.DisposeAsync();
    }

    [Fact]
    public async Task FED_U_108_A_batch_is_stored_with_its_place_or_not_at_all_and_counts_once()
    {
        var site = await SessionAsync();
        var (first, second) = (Event("a.one"), Event("a.two"));
        await site.SendAsync(Batch("log", 7, first, second));
        site.Stored.ShouldBe([7UL]);
        (await PlacesAsync()).ShouldBe([("log", "1", 7L)]);

        // The same again after a cut, and one that is new.
        site = await SessionAsync();
        await site.SendAsync(Batch("log", 9, second, Event("a.three")));
        await using (var db = _central.Database())
        {
            db.Events.Select(e => e.Kind).ToList().ShouldBe(["a.one", "a.two", "a.three"], ignoreOrder: true);
            db.Events.ToList().ShouldAllBe(e => e.LinkId == _link.Value && e.SiteId == _child.Id.Value);
        }

        // The database is away: the child gets no answer, and nothing is lost.
        _central.DatabaseFails = true;
        var sending = site.SendAsync(Batch("log", 12, Event("a.four")));
        _clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Yield();
        (site.Session.Ending, site.Stored.Count).ShouldBe((null, 1));
        _central.DatabaseFails = false;
        await Eventually.UntilAsync(() =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            return Task.FromResult(sending.IsCompleted);
        }, ct: Ct);
        site.Stored.ShouldBe([9UL, 12UL]);
        (await PlacesAsync()).ShouldBe([("log", "1", 12L)]);
    }

    [Fact]
    public async Task FED_U_109_Only_the_newest_session_of_a_link_stores()
    {
        var old = await SessionAsync();
        var now = await SessionAsync();
        await old.SendAsync(Batch("log", 7, Event("a.late")));
        old.Stored.ShouldBeEmpty();
        old.Session.Ending!.Reason.ShouldBe(FedErrors.LinkReplacedCode);
        await now.SendAsync(Batch("log", 3, Event("a.new")));
        await using var db = _central.Database();
        db.Events.Single().Kind.ShouldBe("a.new");
        (await PlacesAsync()).ShouldBe([("log", "1", 3L)]);
    }

    [Fact]
    public async Task FED_U_110_After_a_cut_only_what_is_open_now_is_open_and_an_alarm_of_the_past_never_is()
    {
        var site = await SessionAsync();
        var (gone, stays) = (Guid.NewGuid(), Guid.NewGuid());
        await site.SendAsync(Batch("log", 10, [Begin(ItemKinds.Alarm), Alarm(gone), Alarm(stays), End(ItemKinds.Alarm)], end: 10));
        (await OpenAsync()).ShouldBe([gone, stays], ignoreOrder: true);

        // Thirty records were written during the cut. An alarm came and went, one came and is open.
        site = await SessionAsync();
        var (over, fresh) = (Guid.NewGuid(), Guid.NewGuid());
        await site.SendAsync(Batch("log", 10, [Begin(ItemKinds.Alarm), Alarm(stays, 900), Alarm(fresh)], end: 40));
        (await OpenAsync()).ShouldBe([gone, stays, fresh], ignoreOrder: true);
        await site.SendAsync(Batch("log", 10, [End(ItemKinds.Alarm)], end: 40));
        (await OpenAsync()).ShouldBe([stays, fresh], ignoreOrder: true);

        await site.SendAsync(Batch("log", 20, [Alarm(over), Alarm(stays, 300), Alarm(gone, closed: true)], end: 41));
        (await OpenAsync()).ShouldBe([stays, fresh], ignoreOrder: true);
        await using (var db = _central.Database())
        {
            db.Alarms.Single(a => a.Id == stays).Priority.ShouldBe(900, "what the log tells of before is older than the set");
            var closed = db.Alarms.Single(a => a.Id == gone);
            (closed.Open, closed.Left).ShouldBe((false, false));
        }

        await site.SendAsync(Batch("log", 35, [Alarm(over, closed: true)], end: 41));
        var late = Guid.NewGuid();
        await site.SendAsync(Batch("log", 39, [Alarm(late)], end: 41));
        (await OpenAsync()).ShouldBe([stays, fresh], ignoreOrder: true);

        // There now: what was not said to be over is open.
        await site.SendAsync(Batch("log", 41, [Alarm(stays, 200)], end: 42));
        (await OpenAsync()).ShouldBe([stays, fresh, late], ignoreOrder: true);
        await site.SendAsync(Batch("log", 42, [Removed(ItemKinds.Alarm, fresh)], end: 42));
        (await OpenAsync()).ShouldBe([stays, late], ignoreOrder: true);
        await using var after = _central.Database();
        (after.Alarms.Single(a => a.Id == stays).Priority, after.Alarms.Single(a => a.Id == fresh).Left).ShouldBe((200, true));
    }

    [Fact]
    public async Task FED_U_111_A_set_takes_away_what_is_not_in_it_and_sets_of_other_kinds_go_on_beside_it()
    {
        var (room, door, lamp) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var site = await SessionAsync();
        await site.SendAsync(Batch("now", 1, Begin(ItemKinds.Location), Location(room), End(ItemKinds.Location), Begin(ItemKinds.Device), Device(door), Device(lamp), Begin(ItemKinds.State), State(door)));
        await site.SendAsync(Batch("now", 2, End(ItemKinds.Device), State(lamp), Begin(ItemKinds.Health), Health("warning"), End(ItemKinds.Health), End(ItemKinds.State)));
        site.Stored.ShouldBe([1UL, 2UL]);
        (await PlacesAsync()).ShouldBeEmpty("what is now has no place to go on from");
        await using (var db = _central.Database())
        {
            (db.Locations.Count(), db.Devices.Count(), db.States.Count()).ShouldBe((1, 2, 2));
            db.ChildSites.Single().Health!.ShouldContain("warning");
        }

        await site.SendAsync(Batch("now", 3, Removed(ItemKinds.Device, lamp)));
        await using (var db = _central.Database())
        {
            db.Devices.Single().Id.ShouldBe(door);
            db.States.Single().Id.ShouldBe(door, "the state goes with its device");
        }

        // The next session begins with other sets. One that was cut takes nothing away.
        site = await SessionAsync();
        await site.SendAsync(Batch("now", 1, Begin(ItemKinds.Device), Device(lamp)));
        await using (var db = _central.Database())
        {
            db.Devices.Count().ShouldBe(2);
        }

        await site.SendAsync(Batch("now", 2, Begin(ItemKinds.Device), Device(lamp), End(ItemKinds.Device), Begin(ItemKinds.State), End(ItemKinds.State), Begin(ItemKinds.Health), End(ItemKinds.Health)));
        await using var after = _central.Database();
        (after.Devices.Single().Id, after.States.Count(), after.ChildSites.Single().Health).ShouldBe((lamp, 0, null));
        after.Locations.Count().ShouldBe(1);
    }

    [Fact]
    public async Task FED_U_112_What_cannot_be_read_is_left_out_and_the_link_goes_on()
    {
        var site = await SessionAsync();
        var foreign = Event("a.foreign");
        foreign.SitePath[0] = Guid.NewGuid().ToString("D");
        var nobody = Event("a.nobody");
        nobody.SitePath.Clear();
        var (text, never, half) = (Event("a.text"), Event("a.never"), Event("a.half"));
        text.Document = ByteString.CopyFromUtf8("{ not json");
        never.At = long.MaxValue;
        half.Document = ByteString.CopyFromUtf8("""{"id":"00000000-0000-0000-0000-000000000001"}""");
        var later = new Item { Kind = "a later release", Id = "1", SitePath = { _child.Id.Value.ToString("D") } };
        await site.SendAsync(Batch("log", 9, foreign, nobody, text, never, half, later, Device(Guid.NewGuid()), new Item(), Event("nul\0l")));
        site.Stored.ShouldBe([9UL]);
        await using (var db = _central.Database())
        {
            var only = db.Events.Single();
            only.Kind.ShouldBe("null");
            only.Document.ShouldContain("\\u0000");
            db.Devices.ShouldBeEmpty("a device is nothing for a log");
        }

        // A way of a later release gets no answer, or the child would think that it was done.
        await site.SendAsync(Batch("erasures2", 1, Event("a.one")));
        await site.SendAsync(new Batch());
        site.Stored.Count.ShouldBe(1);
    }

    [Fact]
    public async Task FED_U_113_What_was_lost_and_left_out_is_counted_and_how_far_behind_the_child_is()
    {
        var site = await SessionAsync();
        await site.SendAsync(Batch("log", 50, [Make(ItemKinds.Gap, Guid.NewGuid(), new GapDocument("log", false, 40))], end: 80));
        var at = _clock.GetUtcNow();
        await site.SendAsync(Batch("log", 60, [Event("a.one"), Make(ItemKinds.Skipped, Guid.NewGuid(), new SkippedDocument(at, 12)), Make(ItemKinds.Skipped, Guid.NewGuid(), new SkippedDocument(at, 3))], end: 90));
        await using var db = _central.Database();
        var cursor = db.Cursors.Single();
        (cursor.Lost, cursor.Skipped, cursor.Behind, cursor.At).ShouldBe((40, 15, 30, at));
        cursor.LostAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task FED_U_114_A_child_that_keeps_to_no_limit_waits()
    {
        var site = await SessionAsync();
        var many = Enumerable.Range(0, CentralLink.MaxItemsPerSecond).Select(_ => new Item()).ToArray();
        await site.SendAsync(Batch("log", 1, many));
        var next = site.SendAsync(Batch("log", 2, Event("a.one")));
        next.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await next;
        site.Stored.ShouldBe([1UL, 2UL]);
    }

    private static Batch Batch(string log, ulong place, params Item[] items) => Batch(log, place, items, 0);

    private static Batch Batch(string log, ulong place, Item[] items, ulong end) =>
        new() { Upto = new Position { Log = log, Incarnation = "1", Position_ = place }, End = end, Items = { items } };

    private Item Make<T>(string kind, Guid id, T document) => new()
    {
        Kind = kind, Id = id.ToString("D"), At = _clock.GetUtcNow().ToUnixTimeMilliseconds(), SitePath = { _child.Id.Value.ToString("D") }, Document = ByteString.CopyFrom(Documents.Write(document)),
    };

    private Item Begin(string of) => Make(ItemKinds.SetBegin, Guid.NewGuid(), new SetDocument(of));

    private Item End(string of) => Make(ItemKinds.SetEnd, Guid.NewGuid(), new SetDocument(of));

    private Item Removed(string of, params Guid[] ids) => Make(ItemKinds.Removed, Guid.NewGuid(), new RemovedDocument(of, ids));

    private Item Event(string kind)
    {
        var id = Guid.NewGuid();
        return Make(ItemKinds.Event, id, new EventDocument(id, kind, EventCategory.Device, Severity.Normal, null, _clock.GetUtcNow(), null, null, "events.title", new Dictionary<string, string>(), new Dictionary<string, WpValue>(), []));
    }

    private Item Alarm(Guid id, int priority = 500, bool closed = false)
    {
        var now = _clock.GetUtcNow();
        return Make(ItemKinds.Alarm, Guid.NewGuid(), new AlarmDocument(id, closed ? "closed" : "raised", Guid.NewGuid(), "door.forced", null, closed ? AlarmHistoryState.Resolved : AlarmHistoryState.Active, priority, 1, "alarms.title",
            new Dictionary<string, string>(), Guid.NewGuid(), now, now, null, null, null, closed ? now : null, null, null, null, 0, false));
    }

    private Item Location(Guid id) => Make(ItemKinds.Location, id, new LocationDocument(id, null, LocalizedName.Of("Hall"), "room", 0));

    private Item Device(Guid id) => Make(ItemKinds.Device, id, new DeviceDocument(id, "Door", "ac.door", "1.0.0", Guid.NewGuid(), true, false));

    private Item State(Guid id) => Make(ItemKinds.State, id, new StateDocument(id, OverallState.Normal, OverallState.Normal, Connectivity.Online, [], false, new Dictionary<string, PropertyDocument>(), [], _clock.GetUtcNow()));

    private Item Health(string overall) => Make(ItemKinds.Health, Guid.NewGuid(), new HealthDocument(overall, 1, 2, ["disk"]));

    private async Task<IReadOnlyList<Guid>> OpenAsync()
    {
        await using var db = _central.Database();
        return [.. db.Alarms.Where(a => a.Open && !a.Held).Select(a => a.Id)];
    }

    private async Task<IReadOnlyList<(string Log, string Incarnation, long Position)>> PlacesAsync() =>
        [.. (await _central.First.Received.PositionsAsync(_link, Ct)).Select(p => (p.Log, p.Incarnation, (long)p.Position_))];

    private async Task<Site> SessionAsync()
    {
        var ends = new CancellationTokenSource();
        _ends.Add(ends);
        var session = new LinkSession(_central.Links.Find(_link)!, (await _central.States.BeginAsync(_link, Ct))!.Value, new Hello(), ends) { Sites = new HashSet<Guid> { _child.Id.Value } };
        return new Site(session, new CentralLink(session, _central.First.Received, _clock, NullLogger.Instance));
    }

    /// <summary>The child, at the other end of a session.</summary>
    private sealed class Site(LinkSession session, CentralLink work)
    {
        private TaskCompletionSource _answered = new();
        private Task? _writing;

        public LinkSession Session => session;

        public List<ulong> Stored { get; } = [];

        /// <summary>Sends, and waits until all answers to it are there.</summary>
        public async Task SendAsync(Batch batch)
        {
            _writing ??= session.WriteAsync((message, _) =>
            {
                if (message.Stored is { } place)
                {
                    Stored.Add(place.Position_);
                }
                else
                {
                    _answered.SetResult();
                }

                return Task.CompletedTask;
            }, CancellationToken.None);
            await work.ReceiveAsync(new Envelope { Batch = batch }, CancellationToken.None);
            _answered = new TaskCompletionSource();
            session.Post(new Envelope { Heartbeat = new Heartbeat() });
            await Task.WhenAny(_answered.Task, _writing);
        }
    }
}
