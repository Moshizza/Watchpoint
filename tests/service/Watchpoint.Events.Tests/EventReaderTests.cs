using Shouldly;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Time;
using Xunit;
using EventCategory = Watchpoint.History.Contracts.EventCategory;

namespace Watchpoint.Events.Tests;

/// <summary>The journal and its numbers as one person may see them (spec EVT §7).</summary>
public sealed class EventReaderTests
{
    private static readonly EventQuery _month = new(T.Now.AddDays(-30), T.Now);

    private readonly FakeHistory _history = new();

    private EventReader Reader() => new(new EventJournal(_history, new OperatorNotes(new RecordingLog(), T.Registry(), new TestClock())), _history);

    [Fact]
    public async Task EVT_U_045_Numbers_of_events_count_only_what_the_reader_sees()
    {
        var door = new EventsLiveTopicTests.User(new FakeScope(false, T.Door), systemEvents: false, personalData: false);
        // What the query claims about the reader is replaced.
        (await StatsAsync(door, _month with { Scope = new FakeScope(true), CanViewSystemEvents = true, PersonalDataOf = new FakeScope(true) })).ShouldBeSuccess();
        var seen = _history.Stats.ShouldNotBeNull();
        seen.SourcesOnly.ShouldBeTrue();
        seen.Events.Scope.ShouldNotBeNull().VisibleDevices.ShouldBe([T.Door]);
        seen.Events.Categories.ShouldNotBeNull().ShouldNotContain(EventCategory.System);

        var everything = new EventsLiveTopicTests.User(new FakeScope(true), systemEvents: true, personalData: true);
        (await StatsAsync(everything, _month with { PersonRef = "badge-1" })).ShouldBeSuccess();
        _history.Stats.SourcesOnly.ShouldBeFalse();
        _history.Stats.Events.Scope.ShouldBeNull();
        (await StatsAsync(door, _month with { PersonRef = "badge-1" })).ShouldFailWith("common.forbidden");
    }

    [Fact]
    public async Task EVT_U_046_A_filter_on_categories_the_reader_may_not_see_gives_nothing()
    {
        _history.Events.Add(T.Row(time: T.Now.AddDays(-1)));
        var reader = new EventsLiveTopicTests.User(new FakeScope(true), systemEvents: false, personalData: true);
        var query = _month with { Categories = [EventCategory.System] };
        (await Reader().QueryAsync(reader, query, new PageRequest(10), CancellationToken.None)).ShouldBeSuccess().Items.ShouldBeEmpty();
        (await StatsAsync(reader, query)).ShouldBeSuccess().ShouldBeEmpty();
        _history.Stats.ShouldBeNull();
        (await Reader().QueryAsync(reader, _month, new PageRequest(10), CancellationToken.None)).ShouldBeSuccess().Items.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task EVT_U_065_Personal_data_is_shown_found_and_counted_only_where_the_reader_has_the_right()
    {
        const string Personal = """{"name":{"k":"str","v":"Ana"}}""";
        var mine = T.Row("credential.rejected", time: T.Now.AddDays(-1), personal: Personal);
        var other = T.Row("credential.rejected", time: T.Now.AddDays(-1), personal: Personal);
        other = other with { Source = other.Source! with { EntityId = T.Door2.Value } };
        var nowhere = T.Row("credential.rejected", time: T.Now.AddDays(-1), source: false, personal: Personal);
        _history.Events.AddRange([mine, other, nowhere]);
        var reader = new EventsLiveTopicTests.User(new FakeScope(true), systemEvents: true, personalData: false) { Personal = new FakeScope(false, T.Door) };

        // The list, and with it every report; one event; the export.
        bool Shown(JournalEvent e) => e.Payload["name"].AsString() == "Ana";
        var list = (await Reader().QueryAsync(reader, _month, new PageRequest(10), CancellationToken.None)).ShouldBeSuccess().Items;
        list.Count.ShouldBe(3);
        list.Where(Shown).Select(e => e.Id).ShouldBe([mine.Id]);
        Shown((await Reader().FindAsync(reader, mine.Id, CancellationToken.None)).ShouldBeSuccess()).ShouldBeTrue();
        Shown((await Reader().FindAsync(reader, other.Id, CancellationToken.None)).ShouldBeSuccess()).ShouldBeFalse();
        Shown((await Reader().FindAsync(reader, nowhere.Id, CancellationToken.None)).ShouldBeSuccess()).ShouldBeFalse();

        var exporter = new Watchpoint.Events.Internal.Export.EventExporter(new EventJournal(_history, new OperatorNotes(new RecordingLog(), T.Registry(), new TestClock())));
        using var file = new MemoryStream();
        var query = await Reader().WithinAsync(reader, _month, CancellationToken.None);
        (await exporter.ExportAsync(query, Watchpoint.Events.Internal.Export.ExportFormat.Csv, file, "en", CancellationToken.None)).ShouldBeSuccess().ShouldBe(3);
        System.Text.Encoding.UTF8.GetString(file.ToArray()).Split("name=Ana").Length.ShouldBe(2, "once");

        // A filter on the person looks only where the reader may see who it was; so do the numbers.
        (await Reader().QueryAsync(reader, _month with { PersonRef = "badge-1" }, new PageRequest(10), CancellationToken.None)).ShouldBeSuccess();
        _history.LastQuery.ShouldNotBeNull().Scope.ShouldNotBeNull().VisibleDevices.ShouldBe([T.Door]);
        (await StatsAsync(reader, _month with { PersonRef = "badge-1" })).ShouldBeSuccess();
        _history.Stats.ShouldNotBeNull().Events.Scope.ShouldNotBeNull().VisibleDevices.ShouldBe([T.Door]);
        reader.Scope = new FakeScope(false, T.Door2);
        (await StatsAsync(reader, _month with { PersonRef = "badge-1" })).ShouldBeSuccess();
        _history.Stats.Events.Scope.ShouldNotBeNull().VisibleDevices.ShouldNotBeNull().ShouldBeEmpty("seen and personal at once");
        (await StatsAsync(reader, _month)).ShouldBeSuccess();
        _history.Stats.Events.Scope.ShouldNotBeNull().VisibleDevices.ShouldBe([T.Door2], "without a person the numbers are as before");
    }

    private Task<Watchpoint.Kernel.Results.Result<IReadOnlyList<HistoryEventStatsRow>>> StatsAsync(EventsLiveTopicTests.User reader, EventQuery query) =>
        Reader().StatsAsync(reader, query, "day", "UTC", [HistoryEventGroup.Kind], 100, CancellationToken.None);
}
