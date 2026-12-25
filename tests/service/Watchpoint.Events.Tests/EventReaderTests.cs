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
        (await StatsAsync(door, _month with { Scope = new FakeScope(true), CanViewSystemEvents = true, CanViewPersonalData = true })).ShouldBeSuccess();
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

    private Task<Watchpoint.Kernel.Results.Result<IReadOnlyList<HistoryEventStatsRow>>> StatsAsync(EventsLiveTopicTests.User reader, EventQuery query) =>
        Reader().StatsAsync(reader, query, "day", "UTC", [HistoryEventGroup.Kind], 100, CancellationToken.None);
}
