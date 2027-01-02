using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Events.Internal.Live;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Ids;
using Watchpoint.Testing.Time;
using Xunit;
using EventCategory = Watchpoint.History.Contracts.EventCategory;

namespace Watchpoint.Events.Tests;

/// <summary>The hub adapter of the <c>events</c> topic (spec EVT §8, registered by T2.15).</summary>
public sealed class EventsLiveTopicTests
{
    private readonly FakeHistory _history = new();
    private readonly TestClock _clock = new();

    private EventsTopic Topic() => new(new EventJournal(_history, new OperatorNotes(new RecordingLog(), T.Registry(), _clock)), _clock);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task EVT_U_027_Events_hub_topic_sends_the_snapshot_then_masked_deltas_within_the_callers_scope()
    {
        _history.Events.Add(T.Row(time: T.Now.AddSeconds(-5)));
        _history.Events.Add(T.Row(time: T.Now.AddSeconds(-4), source: false));
        var inner = Topic();
        var live = new EventsLiveTopic(inner, NullLogger<EventsLiveTopic>.Instance);
        live.Name.ShouldBe("events");
        live.Permission!.Value.Value.ShouldBe(EventPermissions.View);
        live.Coalescable.ShouldBeFalse();

        // An operator scoped to the door, without system events or personal data.
        var user = new User(new FakeScope(false, T.Door), systemEvents: false, personalData: false);
        var sink = new Sink();
        var created = await live.CreateAsync(user, Json("""{"kind":["doorPosition.*","credential.*"]}"""), resumeFrom: null, sink, CancellationToken.None);
        await using var subscription = created.Value;
        var outcome = await subscription.StartAsync(CancellationToken.None);

        outcome.Resumed.ShouldBeFalse();
        var snapshot = sink.Snapshots.ShouldHaveSingleItem().Cast<EventLiveItem>().ToList();
        snapshot.Count.ShouldBe(1); // the global event without a source needs admin.systemEvents.view
        Dto(snapshot[0])["kind"]!.GetValue<string>().ShouldBe("doorPosition.forced");

        // Deltas: matching, visible, masked; others are dropped.
        var personal = new Dictionary<string, WpValue> { ["holder"] = WpValue.String("Ana") };
        inner.Publish(T.Event("credential.granted", source: T.Source(), payload: personal, personal: ["holder"]));
        inner.Publish(T.Event("credential.granted", source: T.Source(TestIds.Device(77))));
        inner.Publish(T.Event("battery.low", source: T.Source()));
        var delta = await sink.NextDeltaAsync();
        delta.Sequence.ShouldBe(outcome.Sequence + 1);
        var dto = Dto((EventLiveItem)delta.Item);
        dto["kind"]!.GetValue<string>().ShouldBe("credential.granted");
        dto["masked"]!.GetValue<bool>().ShouldBeTrue();
        dto["payload"]!["holder"]!["v"]!.GetValue<string>().ShouldBe(PersonalData.MaskText);
        // The two events above it were dropped: the next delta is the next matching, visible event.
        inner.Publish(T.Event("doorPosition.forced", source: T.Source()));
        var next = await sink.NextDeltaAsync();
        Dto((EventLiveItem)next.Item)["kind"]!.GetValue<string>().ShouldBe("doorPosition.forced");
        next.Sequence.ShouldBe(delta.Sequence + 1);
    }

    [Fact]
    public async Task EVT_U_064_The_live_list_shows_personal_data_only_of_devices_the_reader_may_see_it_of()
    {
        const string Personal = """{"holder":{"k":"str","v":"Ana"}}""";
        var inner = Topic();
        _history.Events.Add(T.Row(time: T.Now.AddSeconds(-5), personal: Personal));
        var user = new User(new FakeScope(true), systemEvents: true, personalData: false) { Personal = new FakeScope(false, T.Door2) };
        var sink = new Sink();
        await using var subscription = (await new EventsLiveTopic(inner, NullLogger<EventsLiveTopic>.Instance).CreateAsync(user, Json("{}"), resumeFrom: null, sink, CancellationToken.None)).Value;
        await subscription.StartAsync(CancellationToken.None);
        Dto((EventLiveItem)sink.Snapshots.ShouldHaveSingleItem()[0])["masked"]!.GetValue<bool>().ShouldBeTrue();

        async Task<string> Next(EventSource? source)
        {
            inner.Publish(T.Event(source: source, payload: new Dictionary<string, WpValue> { ["holder"] = WpValue.String("Ana") }, personal: ["holder"]));
            return Dto((EventLiveItem)(await sink.NextDeltaAsync()).Item)["payload"]!["holder"]!["v"]!.GetValue<string>();
        }

        (await Next(T.Source(T.Door2))).ShouldBe("Ana");
        (await Next(T.Source())).ShouldBe(PersonalData.MaskText);
        (await Next(null)).ShouldBe(PersonalData.MaskText, "an event without a device needs the right for the whole site");
        user.Personal = new FakeScope(true);
        (await Next(null)).ShouldBe("Ana");
        user.Personal = new FakeScope(false);
        (await Next(T.Source(T.Door2))).ShouldBe(PersonalData.MaskText, "a right taken away holds for the next message");
    }

    [Fact]
    public async Task EVT_U_047_A_client_gets_the_events_that_the_history_has_not_written_yet_each_one_once()
    {
        var stored = T.Row(time: T.Now.AddSeconds(-5));
        _history.Events.Add(stored);
        var inner = Topic();
        var live = new EventsLiveTopic(inner, NullLogger<EventsLiveTopic>.Instance);

        // The history has the first one meanwhile, and what it says counts; the last two are not for this client.
        inner.Publish(T.Event("battery.low", source: T.Source(), time: stored.ReceivedTime) with { Id = stored.Id });
        var unstored = T.Event(source: T.Source(), time: T.Now.AddSeconds(-1));
        inner.Publish(unstored);
        inner.Publish(T.Event(source: T.Source(TestIds.Device(77))));
        inner.Publish(T.Event("alarm.raised", EventCategory.Alarm, source: T.Source()));

        var user = new User(new FakeScope(false, T.Door), systemEvents: false, personalData: false);
        var sink = new Sink();
        var during = T.Event(source: T.Source(), time: T.Now);
        _history.OnQuery = () => inner.Publish(during);
        await using var subscription = (await live.CreateAsync(user, Json("{}"), resumeFrom: null, sink, CancellationToken.None)).Value;
        await subscription.StartAsync(CancellationToken.None);

        var snapshot = sink.Snapshots.ShouldHaveSingleItem().Cast<EventLiveItem>().ToList();
        snapshot.Select(i => i.Id).ShouldBe([during.Id, unstored.Id, stored.Id], "the newest first");
        Dto(snapshot[^1])["kind"]!.GetValue<string>().ShouldBe(stored.Kind);

        // Published after the subscription, but it was in the snapshot: it does not come again.
        var next = T.Event(source: T.Source());
        inner.Publish(next);
        ((EventLiveItem)(await sink.NextDeltaAsync()).Item).Id.ShouldBe(next.Id);
    }

    [Fact]
    public async Task EVT_U_048_What_was_recorded_before_the_node_followed_the_log_is_read_from_the_place_where_the_history_ends()
    {
        var registry = T.Registry();
        var log = new UnstoredLog(registry) { Answers = false };
        var topic = new EventsTopic(
            new EventJournal(_history, new OperatorNotes(new RecordingLog(), registry, _clock)), _clock,
            unstored: new UnstoredEvents(log, log, registry, new RecordProjector(registry, new FakeSources(), new PersonalData(new FakeCatalog())), NullLogger<UnstoredEvents>.Instance));
        async Task<IEnumerable<Guid>> SnapshotAsync()
        {
            using var subscription = topic.Subscribe(new EventFilter());
            return (await topic.SnapshotAsync(subscription, new(default, default) { CanViewSystemEvents = true }, CancellationToken.None)).Value.Select(e => e.Id);
        }

        (await SnapshotAsync()).ShouldBeEmpty("the log does not answer");
        log.Answers = true;
        (await SnapshotAsync()).ShouldBe([log.Records[^1].Envelope.Id, log.Records[^2].Envelope.Id], ignoreOrder: true);
        (await SnapshotAsync()).Count().ShouldBe(2);
        log.Froms.ShouldBe([42], "read once, after what the history has");
    }

    [Fact]
    public void EVT_U_049_The_recent_events_are_limited_in_number_and_age()
    {
        var recent = new RecentEvents(_clock);
        var first = T.Event();
        recent.Add(first);
        recent.Add(first);
        recent.All().ShouldHaveSingleItem();
        _clock.Advance(RecentEvents.Age + TimeSpan.FromSeconds(1));
        recent.All().ShouldBeEmpty();
        for (var i = 0; i < RecentEvents.Capacity + 10; i++)
        {
            recent.Add(T.Event());
        }

        recent.All().Count.ShouldBe(RecentEvents.Capacity);
    }

    /// <summary>A system stream of which the history has the records up to 41.</summary>
    private sealed class UnstoredLog(ILogRecordTypeRegistry registry) : IEventLogStatistics, IEventLogReader
    {
        public bool Answers { get; set; }

        public List<long> Froms { get; } = [];

        public List<LogRecord> Records { get; } = [.. Enumerable.Range(40, 4).Select(n => new LogRecord(n, new LogEnvelope(
            Guid.CreateVersion7(), HistoryRecordKinds.SysEvent, T.Now.AddSeconds(n - 50), null, 0, null, null, RecordOrigin.System, RecordCorrelation.None,
            registry.SerializeBody(HistoryRecordKinds.SysEvent, new SysEventBody("test.live", new Dictionary<string, WpValue>())))))];

        ValueTask<EventLogStatistics?> IEventLogStatistics.ReadAsync(CancellationToken ct) => ValueTask.FromResult(
            Answers ? new EventLogStatistics(1, 1, 0, null, [new EventLogConsumerStatistics(HistoryConsumers.SystemEvents, 2, 41)], 1, null, TimeSpan.FromDays(1), false) : null);

        public async IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Froms.Add(fromSequence);
            foreach (var record in Records.Where(r => r.Sequence >= fromSequence))
            {
                yield return record;
            }
        }

        public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task EVT_U_028_Events_hub_topic_filter_is_validated_and_can_be_updated()
    {
        var live = new EventsLiveTopic(Topic(), NullLogger<EventsLiveTopic>.Instance);
        var admin = new User(new FakeScope(true), systemEvents: true, personalData: true);

        var bad = await live.CreateAsync(admin, Json("""{"minSeverity":"loud","location":["not-a-guid"]}"""), null, new Sink(), CancellationToken.None);
        bad.IsSuccess.ShouldBeFalse();
        bad.Error!.Code.ShouldBe(ApiErrors.LiveFilterInvalid([]).Code);
        bad.Error.FieldErrors.Select(f => f.Path).ShouldBe(["/minSeverity", "/location"], ignoreOrder: true);

        var parsed = EventsLiveTopic.Parse(Json("""{"category":["device"],"minSeverity":"warning","includeHealth":false,"alarms":true}""")).Value;
        parsed.Categories.ShouldBe([EventCategory.Device]);
        parsed.MinSeverity.ShouldBe(Watchpoint.Model.Contracts.Severity.Warning);
        parsed.IncludeHealth.ShouldBeFalse();
        parsed.IncludeAlarmActivity.ShouldBeTrue();
        EventsLiveTopic.Parse(Json("{}")).Value.IncludeHealth.ShouldBeTrue();

        var inner = Topic();
        live = new EventsLiveTopic(inner, NullLogger<EventsLiveTopic>.Instance);
        var sink = new Sink();
        await using var subscription = (await live.CreateAsync(admin, Json("""{"kind":["battery.*"]}"""), null, sink, CancellationToken.None)).Value;
        await subscription.StartAsync(CancellationToken.None);
        (await subscription.UpdateFilterAsync(Json("""{"kind":["doorPosition.*"]}"""), CancellationToken.None)).IsSuccess.ShouldBeTrue();
        sink.Resyncs.ShouldBe(["filterInvalidated"]);
        sink.Snapshots.Count.ShouldBe(2);
        inner.Publish(T.Event("battery.low", source: T.Source()));
        inner.Publish(T.Event("doorPosition.forced", source: T.Source()));
        Dto((EventLiveItem)(await sink.NextDeltaAsync()).Item)["kind"]!.GetValue<string>().ShouldBe("doorPosition.forced");
        (await subscription.UpdateFilterAsync(Json("""{"category":"device"}"""), CancellationToken.None)).IsSuccess.ShouldBeFalse();
    }

    private static System.Text.Json.Nodes.JsonNode Dto(EventLiveItem item)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(item.EventJson)!;
        node["id"]!.GetValue<Guid>().ShouldBe(item.Id);
        return node;
    }

    [Fact]
    public async Task EVT_U_040_Events_hub_topic_follows_a_right_that_ends_or_begins_without_a_change_of_data()
    {
        var inner = Topic();
        var live = new EventsLiveTopic(inner, NullLogger<EventsLiveTopic>.Instance);
        var user = new User(new FakeScope(false, T.Door, TestIds.Device(77)), systemEvents: false, personalData: false);
        var sink = new Sink();
        await using var subscription = (await live.CreateAsync(user, Json("{}"), resumeFrom: null, sink, CancellationToken.None)).Value;
        await subscription.StartAsync(CancellationToken.None);

        // The right on the door ends: what is published from now on is not sent.
        user.Scope = new FakeScope(false, TestIds.Device(77));
        inner.Publish(T.Event("battery.low", source: T.Source()));
        inner.Publish(T.Event("battery.low", source: T.Source(TestIds.Device(77))));
        var first = await sink.NextDeltaAsync();
        Dto((EventLiveItem)first.Item)["source"]!.ToJsonString().ShouldContain(TestIds.Device(77).Value.ToString());

        // It begins again: the resync of rights.changed reads the rights anew.
        _history.Events.Add(T.Row(time: T.Now.AddSeconds(-5)));
        sink.Snapshots.Clear();
        await subscription.ResyncAsync("rightsChanged", CancellationToken.None);

        // Neither the row of the door nor what was published about it; the event of the other device is still there.
        sink.Snapshots.ShouldHaveSingleItem().Cast<EventLiveItem>().ShouldHaveSingleItem().Id.ShouldBe(((EventLiveItem)first.Item).Id);
        user.Scope = new FakeScope(false, T.Door);
        sink.Snapshots.Clear();
        await subscription.ResyncAsync("rightsChanged", CancellationToken.None);
        var ofTheDoor = sink.Snapshots.ShouldHaveSingleItem().Cast<EventLiveItem>().ToList();
        ofTheDoor.Count.ShouldBe(2, "as in the history: also what happened while the right was gone");
        ofTheDoor.ShouldAllBe(i => Dto(i)["source"]!.ToJsonString().Contains(T.Door.Value.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task API_U_104_Events_are_dropped_on_a_change_of_rights_before_the_rights_are_read()
    {
        var inner = Topic();
        var live = new EventsLiveTopic(inner, NullLogger<EventsLiveTopic>.Instance);
        var user = new User(new FakeScope(false, T.Door), systemEvents: false, personalData: false);
        var sink = new Sink();
        await using var subscription = (await live.CreateAsync(user, Json("{}"), resumeFrom: null, sink, CancellationToken.None)).Value;
        await subscription.StartAsync(CancellationToken.None);
        sink.Snapshots.Clear();

        user.Unreadable = true;
        await Should.ThrowAsync<TimeoutException>(async () => await subscription.ResyncAsync("rightsChanged", CancellationToken.None));
        inner.Publish(T.Event("battery.low", source: T.Source()));

        sink.Resyncs.ShouldBe(["rightsChanged"]);
        sink.Snapshots.ShouldBeEmpty();
        sink.Deltas.ShouldBeEmpty();
    }

    [Fact]
    public async Task EVT_U_072_Events_go_on_when_a_resync_that_failed_is_asked_again()
    {
        var inner = Topic();
        var live = new EventsLiveTopic(inner, NullLogger<EventsLiveTopic>.Instance);
        var user = new User(new FakeScope(false, T.Door), systemEvents: false, personalData: false);
        var sink = new Sink();
        await using var subscription = (await live.CreateAsync(user, Json("{}"), resumeFrom: null, sink, CancellationToken.None)).Value;
        await subscription.StartAsync(CancellationToken.None);
        sink.Snapshots.Clear();
        user.Unreadable = true;
        await Should.ThrowAsync<TimeoutException>(async () => await subscription.UpdateFilterAsync(Json("""{"kind":["battery.*"]}"""), CancellationToken.None));
        inner.Publish(T.Event("battery.low", source: T.Source()));
        inner.Publish(T.Event("doorPosition.forced", source: T.Source()));

        // What the connection does after a failure (API §8.6).
        user.Unreadable = false;
        await subscription.ResyncAsync("filterInvalidated", CancellationToken.None);

        var shown = sink.Snapshots.ShouldHaveSingleItem().ShouldHaveSingleItem().ShouldBeOfType<EventLiveItem>();
        Dto(shown)["kind"]!.GetValue<string>().ShouldBe("battery.low", "what happened meanwhile, by the new filter");
        inner.Publish(T.Event("battery.low", source: T.Source()));
        await sink.NextDeltaAsync();
    }

    internal sealed class User(IVisibleScope scope, bool systemEvents, bool personalData) : ICurrentUser
    {
        public IVisibleScope Scope { get; set; } = scope;

        /// <summary>Where the reader may see personal data.</summary>
        public IVisibleScope Personal { get; set; } = new FakeScope(personalData);

        /// <summary>The rights cannot be read.</summary>
        public bool Unreadable { get; set; }

        public bool IsAuthenticated => true;

        public UserId UserId => TestIds.User(5);

        public SessionId SessionId => SessionId.From(Guid.CreateVersion7());

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(
            permission.Value switch
            {
                EventPermissions.SystemEventsView => systemEvents,
                EventPermissions.PersonalDataView => Personal.IsEverything || Personal.Devices!.Count > 0,
                _ => true,
            });

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) =>
            Unreadable ? throw new TimeoutException("rights") : ValueTask.FromResult(permission.Value == EventPermissions.PersonalDataView ? Personal : Scope);
    }

    private sealed class Sink : ILiveSink
    {
        private readonly System.Threading.Channels.Channel<(long Sequence, object Item)> _deltas =
            System.Threading.Channels.Channel.CreateUnbounded<(long, object)>();

        public string SubscriptionId => "s1";

        public List<IReadOnlyList<object>> Snapshots { get; } = [];

        public List<(long Sequence, object Item)> Deltas { get; } = [];

        public List<string> Resyncs { get; } = [];

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last)
        {
            lock (Snapshots)
            {
                Snapshots.Add(items);
            }
        }

        public void Delta(long sequence, object item, string? coalesceKey)
        {
            lock (Deltas)
            {
                Deltas.Add((sequence, item));
            }

            _deltas.Writer.TryWrite((sequence, item));
        }

        public void Resync(string reason) => Resyncs.Add(reason);

        public async Task<(long Sequence, object Item)> NextDeltaAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await _deltas.Reader.ReadAsync(timeout.Token);
        }
    }
}
