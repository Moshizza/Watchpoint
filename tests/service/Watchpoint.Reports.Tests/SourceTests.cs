using System.Text.Json;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Providers;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Time;
using Xunit;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Reports.Tests;

/// <summary>The data sources (spec RPT §5) and the standard templates.</summary>
public sealed class SourceTests
{
    private const string Week = """{"range":{"relative":"previousDays:7"}""";

    private readonly FakeAlarms _alarms = new();
    private readonly FakeEvents _events = new();
    private readonly LocationNames _locations = new(new Places());

    private IReadOnlyList<IReportDataSource> All() =>
        [new AlarmStatsSource(_alarms, _locations), new AlarmListSource(_alarms, _locations, new FakeUserNames((TestIds.User(7), "Ana Lopez"))), new EventCountsSource(_events, _events, _locations)];

    private static Dictionary<string, JsonElement> Arguments(string json) => R.Json(json).EnumerateObject().ToDictionary(m => m.Name, m => m.Value);

    private static ReportContext Context(ICurrentUser reader, string culture = "en", int rows = 200) => new(reader, culture, "Europe/Paris", R.Now, rows);

    private static HistoryAlarmStatsRow Row(string? rule = null, int? band = null, Guid? source = null, string? name = null, Guid? location = null, long raised = 1, DateTimeOffset? period = null) =>
        new(period, rule, source, name, location, band, null, raised, 1, 1, 0, 30, 60, 90, 120, 240);

    [Fact]
    public async Task RPT_U_005_Alarm_statistics_ask_the_alarm_module_for_the_reader()
    {
        var reader = new Reader("alarms.view");
        _alarms.StatsRows = _ =>
        [
            Row("door.forced", 1, period: new DateTimeOffset(2026, 12, 20, 23, 0, 0, TimeSpan.Zero), location: Places.NorthFloor.Value, raised: 5), Row("old.rule", 0, location: Places.SouthFloor.Value),
        ];
        var set = (await All()[0].ReadAsync(Arguments(Week + $$""","period":"day","groupBy":"rule","thenBy":"band","locations":["{{Places.North.Value}}"]}"""), Context(reader, "fr"), R.Ct)).ShouldBeSuccess();
        var (asked, query) = _alarms.Stats.ShouldHaveSingleItem();
        asked.ShouldBeSameAs(reader);
        (query.Alarms.From, query.Alarms.To).ShouldBe((new DateTimeOffset(2026, 12, 16, 23, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 23, 23, 0, 0, TimeSpan.Zero)));
        query.Alarms.LocationsSubtree.ShouldBe([Places.North]);
        (query.Period, query.TimeZone).ShouldBe(("day", "Europe/Paris"));
        query.GroupBy.ShouldBe([HistoryAlarmGroup.Rule, HistoryAlarmGroup.Band]);
        query.Bands.ShouldBe([1, 100, 600]);
        object? Of(int row, string column) => set.Rows[row][set.IndexOf(column)];
        (Of(0, "rule"), Of(0, "band"), Of(0, "location"), Of(0, "raised"), Of(0, "acknowledgeP90")).ShouldBe(("Porte forcée", "alarms.bands.high", "North / Étage 1", 5L, 60.0));
        (Of(1, "rule"), Of(1, "location")).ShouldBe(("old.rule", "South / Étage 1"));
        set.Periods.ShouldNotBeNull().Count.ShouldBe(7);
        set.Columns[set.IndexOf("band")].Values.ShouldBe(["alarms.bands.critical", "alarms.bands.high", "alarms.bands.low"]);
    }

    [Fact]
    public async Task RPT_U_083_The_bands_have_the_colours_of_the_site_on_white()
    {
        var places = new Places();
        var bands = new AlarmStatsSource(_alarms, new LocationNames(places));
        async Task<IReadOnlyDictionary<string, string>> ColoursAsync()
        {
            var set = (await bands.ReadAsync(Arguments(Week + ""","groupBy":"band"}"""), Context(new Reader()), R.Ct)).ShouldBeSuccess();
            return set.Columns[set.IndexOf("band")].Colours.ShouldNotBeNull();
        }

        _alarms.StatsRows = _ => [Row(band: 0)];
        var ofSkin = await ColoursAsync();
        ofSkin.Keys.ShouldBe(["alarms.bands.critical", "alarms.bands.high", "alarms.bands.low"]);
        places.Site = places.Site with
        {
            Appearance = new("dawn")
            {
                Colours = new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    ["light"] = new Dictionary<string, string> { ["prio-low"] = "#1d5fa0" },
                    ["dark"] = new Dictionary<string, string> { ["prio-high"] = "#ffffff" },
                },
            },
        };
        (await ColoursAsync()).ShouldBe(new Dictionary<string, string>(ofSkin) { ["alarms.bands.low"] = "#1d5fa0" }, ignoreOrder: true);
    }

    [Fact]
    public async Task RPT_U_005_Two_sources_of_the_same_name_stay_two()
    {
        var (a, b, c) = (Guid.Parse("00000000-0000-7000-8000-00000000aaaa"), Guid.Parse("00000000-0000-7000-8000-00000000bbbb"), Guid.CreateVersion7());
        _alarms.StatsRows = _ => [Row(source: a, name: "Door"), Row(source: b, name: "Door"), Row(source: c, name: "Gate"), Row()];
        var set = (await All()[0].ReadAsync(Arguments(Week + ""","groupBy":"source"}"""), Context(new Reader()), R.Ct)).ShouldBeSuccess();
        set.Rows.Select(r => r[set.IndexOf("source")]).ShouldBe(["Door (…aaaa)", "Door (…bbbb)", "Gate", null]);
    }

    [Fact]
    public async Task RPT_U_012_A_list_of_alarms_reads_pages_up_to_the_limit()
    {
        _alarms.Alarms.AddRange(Enumerable.Range(0, 2500).Select(i => new AlarmHistoryRow(Guid.CreateVersion7(), R.Now.AddMinutes(-i), TestIds.User(1).Value, "door.forced", 1, null, "Door " + i, Places.NorthFloor.Value,
            null, AlarmHistoryState.ActiveResolved, 300, 1 + (i % 1000), 1, R.Now, R.Now.AddMinutes(-i).AddSeconds(42), TestIds.User(7).Value, null, null, null, "=1+1", 0, true)));
        var source = All()[1];
        var set = (await source.ReadAsync(Arguments(Week + ""","maxPriority":600,"falseAlarms":true}"""), Context(new Reader(), rows: 2100), R.Ct)).ShouldBeSuccess();
        (set.Rows.Count, set.Truncated).ShouldBe((2100, true));
        _alarms.Lists.Select(l => l.Page.Limit).ShouldBe([1000, 1000, 101]);
        _alarms.Lists.ShouldAllBe(l => l.Query.MaxPriority == 600 && l.Query.FalseAlarm == true);
        set.Columns.Zip(set.Rows[0]).ToDictionary(p => p.First.Name, p => p.Second).ShouldSatisfyAllConditions(
            r => r["band"].ShouldBe("alarms.bands.critical"), r => r["state"].ShouldBe("alarms.states.activeResolved"), r => r["acknowledgedBy"].ShouldBe("Ana Lopez"),
            r => r["timeToAcknowledge"].ShouldBe(42.0), r => r["location"].ShouldBe("North / Floor 1"), r => r["closedBy"].ShouldBeNull(), r => r["priority"].ShouldBe(1L));
        (await source.ReadAsync(Arguments(Week + "}"), Context(new Reader(), rows: 2500), R.Ct)).ShouldBeSuccess().Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task RPT_U_005_Numbers_of_events_have_names()
    {
        _events.Rows = [new(null, "identity.signInFailed", 2, 3, null, 9), new(null, "vendor.special", 0, 6, Places.SouthFloor.Value, 1)];
        var reader = new Reader();
        var set = (await All()[2].ReadAsync(Arguments(Week + ""","groupBy":"kind","thenBy":"severity","minSeverity":"normalActive"}"""), Context(reader), R.Ct)).ShouldBeSuccess();
        var asked = _events.Stats.ShouldHaveSingleItem();
        asked.Reader.ShouldBeSameAs(reader);
        asked.GroupBy.ShouldBe([HistoryEventGroup.Kind, HistoryEventGroup.Severity]);
        asked.Query.MinSeverity.ShouldBe(Model.Contracts.Severity.NormalActive);
        var format = new ValueFormatter("en", "UTC", new ReportTexts().For("en"));
        set.Rows.Select(r => format.Format(r[set.IndexOf("kind")], DataType.Term)).ShouldBe(["Sign-in failed", "special"]);
        set.Rows[0][set.IndexOf("severity")].ShouldBe("eventJournal.severity.warning");
        set.Rows[1][set.IndexOf("category")].ShouldBe("eventJournal.category.device");
    }

    [Theory]
    [InlineData("day", "2026-10-24T10:00:00Z", "2026-10-26T10:00:00Z", 3)]
    [InlineData("hour", "2026-10-24T23:30:00Z", "2026-10-25T03:00:00Z", 4)]
    [InlineData("week", "2026-12-01T00:00:00Z", "2026-12-24T00:00:00Z", 4)]
    [InlineData("month", "2026-10-31T23:30:00Z", "2026-12-24T00:00:00Z", 2)]
    public void RPT_U_005_The_periods_of_a_range_are_complete(string period, string from, string to, int count)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var starts = SourceArguments.PeriodsOf(period, DateTimeOffset.Parse(from, culture), DateTimeOffset.Parse(to, culture), "Europe/Paris").ShouldNotBeNull();
        starts.Count.ShouldBe(count);
        starts[0].ShouldBeLessThanOrEqualTo(DateTimeOffset.Parse(from, culture));
        starts.ShouldBeInOrder();
    }

    [Theory]
    [InlineData("en")]
    [InlineData("fr")]
    [InlineData("ar")]
    public async Task RPT_U_026_The_alarm_statistics_are_the_reference(string culture)
    {
        _alarms.StatsRows = q =>
        {
            var n = q.Alarms.To > R.Now.AddDays(-20) ? 1 : 2;
            var day = new DateTimeOffset(2026, 12, 1, 23, 0, 0, TimeSpan.Zero);
            return q.Period is not null ? [.. Enumerable.Range(0, 20).SelectMany(i => Enumerable.Range(0, 3).Select(b => Row(band: b, raised: 1 + (((i * 7) + (b * 5)) % 11), period: day.AddDays(i))))]
                : q.GroupBy.Count == 0 ? [Row(raised: 340 * n)]
                : q.GroupBy[0] == HistoryAlarmGroup.Rule ? [Row("door.forced", raised: 200), Row("tamper", raised: 140)]
                : q.GroupBy[0] == HistoryAlarmGroup.Location ? [Row(location: Places.NorthFloor.Value, raised: 240), Row(location: Places.SouthFloor.Value, raised: 90), Row(raised: 10)]
                : [.. Enumerable.Range(1, 8).Select(i => Row(source: TestIds.Device(i).Value, name: "Door " + i, raised: 80 / i))];
        };
        var template = TemplateStore.Standard.Single(t => t.Key == "std.alarmStatistics");
        var catalogue = new DataSourceCatalogue(All());
        new TemplateValidator(catalogue).Validate(template).ShouldBeEmpty();
        var executor = new ReportExecutor(catalogue, new TemplateValidator(catalogue), _locations, new ReportTexts(), new TestClock(R.Now));
        var data = (await executor.RunAsync(new ReportRequest(template, new Dictionary<string, JsonElement>(), culture, "Europe/Paris", 200), new Reader("alarms.view"), R.Ct)).ShouldBeSuccess();
        R.Golden($"std.alarmStatistics-{culture}.html", new HtmlRenderer(new ReportTexts()).Render(data, R.Ct));
    }

    [Fact]
    public async Task RPT_U_010_Who_does_not_see_everything_is_told_that_alarms_of_deleted_rules_are_missing()
    {
        var template = R.Template(new TableBlock("a", R.Data("alarms.list")), new TableBlock("b", R.Data("alarms.stats")));
        var executor = R.Executor([.. All()]);
        foreach (var (reader, times) in new[] { (new Reader("alarms.view"), 0), (new Reader("alarms.view") { VisibleDevices = [] }, 1) })
        {
            var data = (await executor.RunAsync(new ReportRequest(template, new Dictionary<string, JsonElement>(), "en", "UTC", 10), reader, R.Ct)).ShouldBeSuccess();
            (new HtmlRenderer(new ReportTexts()).Render(data, R.Ct).Split("Alarms of deleted rules are not included.").Length - 1).ShouldBe(times);
        }
    }

    [Fact]
    public async Task RPT_U_010_Names_of_places_the_reader_cannot_see_are_left_out()
    {
        var names = await _locations.LocationsAsync([Places.NorthFloor, Places.SouthFloor], new Reader { VisibleDevices = [], VisibleLocations = [Places.NorthFloor] }, "en", R.Ct);
        names.ShouldBe(["North / Floor 1"]);
        (await _locations.LocationsAsync([Places.NorthFloor, Places.SouthFloor], new Reader(), "fr", R.Ct)).ShouldBe(["North / Étage 1", "South / Étage 1"]);
    }
}
