using System.Text.Json;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Time;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Model.Contracts;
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
using EventCategory = Watchpoint.History.Contracts.EventCategory;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Reports.Tests;

/// <summary>The sources beside alarms and numbers of events, and the standard templates over all of them (spec RPT §5, §7).</summary>
public sealed class MoreSourceTests
{
    private static readonly DateTimeOffset _noon = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeAlarms _alarms = new();
    private readonly FakeEvents _events = new();
    private readonly FakeCommands _commands = new();
    private readonly FakeAudit _audit = new();
    private readonly FakeMaintenance _maintenance = new();
    private readonly FakeUserNames _users = new((TestIds.User(7), "Ana Lopez"), (TestIds.User(8), "Bilal Haddad"));
    private readonly FakeSeries _series = new();
    private readonly FakeGroups _groups = new();
    private readonly Places _places = new();
    private readonly LocationNames _locations;

    public MoreSourceTests() => _locations = new(_places);

    private Dictionary<string, IReportDataSource> All() => new IReportDataSource[]
    {
        new AlarmStatsSource(_alarms, _locations), new AlarmListSource(_alarms, _locations, _users), new EventCountsSource(_events, _events, _locations), new EventListSource(_events, _locations),
        new NotesSource(_events, _locations, _users), new AccessSummarySource(_events, _locations), new AccessDenialsSource(_events, _locations), new AvailabilitySource(_events, _locations),
        new IntrusionListSource(_events, _locations), new IntrusionArmingSource(_events, _locations, new OpeningHours()), new OperatorsSource(_alarms, _users, _groups), new CommandListSource(_commands, _users, _groups),
        new CommandStatsSource(_commands, _users, _groups), new PropertySeriesSource(_series, _places, new FakeTypes()), new AuditSource(_audit, new ReportTexts()), new MaintenanceSource(_maintenance, _locations, _users),
    }.ToDictionary(s => s.Descriptor.Key);

    private async Task<List<Dictionary<string, object?>>> ReadAsync(string source, string more = "", string range = """{"relative":"previousDays:7"}""", int rows = 200)
    {
        var arguments = R.Json($$"""{"range":{{range}}{{more}}}""").EnumerateObject().ToDictionary(m => m.Name, m => m.Value);
        var set = (await All()[source].ReadAsync(arguments, new ReportContext(new Reader(), "en", "Europe/Paris", R.Now, rows), R.Ct)).ShouldBeSuccess();
        return [.. set.Rows.Select(r => set.Columns.Zip(r).ToDictionary(p => p.First.Name, p => p.Second))];
    }

    [Fact]
    public void RPT_U_004_Every_source_declares_who_may_use_it_and_has_its_texts()
    {
        foreach (var (key, source) in All())
        {
            var d = source.Descriptor;
            d.Arguments.ShouldContain(a => a.Name == "range" && a.Kind == ParameterKind.TimeRange && a.Required, key);
            d.Columns.Select(c => c.Name).ShouldBeUnique(key);
            foreach (var culture in new[] { "en", "fr", "ar" })
            {
                var texts = new ReportTexts().For(culture);
                foreach (var text in d.Columns.Select(c => "reports.columns." + c.Name).Concat(d.Columns.SelectMany(c => c.Values ?? [])).Append(d.LabelKey))
                {
                    texts.Of(text).ShouldNotBe(text[(text.LastIndexOf('.') + 1)..], $"{culture} {text}");
                }
            }
        }

        // Without a permission of its own only what is the reader's own is shown.
        All().Where(s => s.Value.Descriptor.Permissions.Count == 0).Select(s => s.Key).ShouldBe(["commands.list", "commands.stats"]);
        All().Where(s => s.Value.Descriptor.Sensitive).Select(s => s.Key).ShouldBe(["operators.performance", "audit.list"]);
        All()["operators.performance"].Descriptor.Permissions.ShouldBe(["alarms.view", "reports.operators"]);
    }

    [Theory]
    [InlineData("operators.performance", "alarms.view", false)]
    [InlineData("operators.performance", "reports.operators", false)]
    [InlineData("operators.performance", "alarms.view,reports.operators", true)]
    [InlineData("maintenance.periods", "config.maintenance", true)]
    [InlineData("maintenance.periods", "admin.audit.view", true)]
    [InlineData("maintenance.periods", "alarms.view", false)]
    [InlineData("commands.list", "", true)]
    public async Task RPT_U_011_A_source_needs_its_permissions(string source, string held, bool allowed)
    {
        var executor = R.Executor([.. All().Values]);
        var template = R.Template(new TableBlock("t", R.Data(source)));
        (await executor.ForbiddenSourceAsync(template, new Reader(held.Split(',')), R.Ct)).ShouldBe(allowed ? null : source);
    }

    [Fact]
    public async Task RPT_U_006_The_work_of_the_operators_is_per_person()
    {
        _alarms.StatsRows = q => q.GroupBy.ShouldHaveSingleItem() == HistoryAlarmGroup.AcknowledgedBy
            ? [new(null, null, null, null, null, null, null, 9, 0, 1, 0, null, null, null, 5, 5), Work(8, 3), Work(7, 12), Work(9, 1)] : [];
        var rows = await ReadAsync("operators.performance");
        rows.Select(r => (r["operator"], r["acknowledged"], r["acknowledgeP90"])).ShouldBe([("Ana Lopez", 12L, 60.0), ("Bilal Haddad", 3L, 60.0), ($"(…{TestIds.User(9).Value.ToString("N")[^4..]})", 1L, 60.0)]);

        static HistoryAlarmStatsRow Work(int user, long count) => new(null, null, null, null, null, null, TestIds.User(user).Value, count, count, count, 0, 30, 60, 90, 120, 240);
    }

    [Fact]
    public async Task RPT_U_007_Times_offline_are_cut_at_the_range()
    {
        // 16 to 23 December in Paris: from 16 December 23:00 UTC, 7 days.
        var start = new DateTimeOffset(2026, 12, 16, 23, 0, 0, TimeSpan.Zero);
        void Offline(int source, DateTimeOffset at) => _events.Journal.Add(E.Event("health.wentOffline", at, source));
        void Online(int source, DateTimeOffset at) => _events.Journal.Add(E.Event("health.cameOnline", at, source));

        // 1: twice within. 2: since before, back after 2 h. 3: until after the end. 4: all the time, since 20 days. 5: back again before the range. 6: only a fault. 7: away longer than is looked back.
        Offline(1, start.AddHours(1));
        Online(1, start.AddHours(2));
        Offline(1, start.AddHours(10));
        Online(1, start.AddHours(13));
        Offline(2, start.AddHours(-5));
        Online(2, start.AddHours(2));
        Offline(3, start.AddDays(6));
        Offline(4, start.AddDays(-20));
        Offline(5, start.AddDays(-9));
        Online(5, start.AddDays(-8));
        _events.Journal.Add(E.Event("health.faultRaised", start.AddDays(1), 6));
        Online(7, start.AddHours(6));

        var rows = (await ReadAsync("devices.availability")).ToDictionary(r => (string)r["source"]!, r => (Hours: (double)r["offline"]! / 3600, Outages: (long)r["outages"]!, Faults: (long)r["faults"]!));
        rows.ShouldBe(new Dictionary<string, (double, long, long)>
        {
            ["Door 1"] = (4, 2, 0),
            ["Door 2"] = (2, 1, 0),
            ["Door 3"] = (24, 1, 0),
            ["Door 4"] = (168, 1, 0),
            ["Door 6"] = (0, 0, 1),
            ["Door 7"] = (6, 1, 0),
        }, ignoreOrder: true);
        ((double)(await ReadAsync("devices.availability")).Single(r => (string)r["source"]! == "Door 3")["availability"]!).ShouldBe(6d / 7, 1e-9);

        // What is still to come is not known.
        _events.Journal.Clear();
        Offline(1, R.Now.AddHours(-1));
        (await ReadAsync("devices.availability", range: $$"""{"from":"{{R.Now.AddHours(-2):O}}","to":"{{R.Now.AddHours(20):O}}"}""")).ShouldHaveSingleItem()["offline"].ShouldBe(3600.0);
    }

    [Fact]
    public async Task RPT_U_008_Passages_per_door_and_refusals_with_what_the_reader_may_see()
    {
        _events.Rows =
        [
            new(null, "accessEvents.granted", null, null, Places.NorthFloor.Value, 90, TestIds.Device(1).Value, "Door 1"), new(null, "accessEvents.denied", null, null, Places.NorthFloor.Value, 10, TestIds.Device(1).Value, "Door 1"),
            new(null, "accessEvents.duress", null, null, Places.SouthFloor.Value, 1, TestIds.Device(2).Value, "Door 2"),
        ];
        var doors = await ReadAsync("access.summary");
        _events.Stats.ShouldHaveSingleItem().Query.Kinds.ShouldBe(["accessEvents.*"]);
        doors.Select(r => (r["source"], r["granted"], r["denied"], r["duress"], r["deniedShare"])).ShouldBe([("Door 1", 90L, 10L, 0L, 0.1), ("Door 2", 0L, 0L, 1L, null)]);

        // The journal masks the holder for who may not see personal data; the report shows what it gets.
        _events.Journal.Add(E.Event("accessEvents.denied", _noon, payload: [("reason", "expired"), ("holderName", "•••")]));
        _events.Journal.Add(E.Event("accessEvents.denied", _noon.AddMinutes(-1), payload: [("reason", "<b>")]));
        (await ReadAsync("access.denials")).Select(r => (r["reason"], r["holder"])).ShouldBe([("reports.denials.expired", "•••"), ("reports.denials.other", null)]);
        _events.Lists.ShouldAllBe(l => l.Query.PersonalDataOf == null && l.Query.Scope == null);
    }

    [Fact]
    public async Task RPT_U_009_Arming_is_judged_at_the_end_of_the_opening_hours()
    {
        DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);
        void Armed(int area, DateTimeOffset at) => _events.Journal.Add(E.Event("armable.armed", at, area));
        void Disarmed(int area, DateTimeOffset at) => _events.Journal.Add(E.Event("armable.disarmed", at, area));

        // 21: armed before the end; 22: 20 minutes after; 23: 2 hours after. The second area is armed on the 21st and never disarmed; the third is never armed.
        Disarmed(1, At(21, 8));
        Armed(1, At(21, 17, 50));
        Disarmed(1, At(22, 8));
        Armed(1, At(22, 18, 20));
        Disarmed(1, At(23, 8));
        Armed(1, At(23, 20));
        Armed(2, At(21, 10));
        Disarmed(3, At(20, 9));

        // Nothing is known of the fourth before it is disarmed on the 23rd: it was armed. The fifth is armed then: it was not.
        Disarmed(4, At(23, 8));
        Armed(5, At(23, 19));
        var rows = await ReadAsync("intrusion.arming", ""","calendar":"opening" """, """{"from":"2026-12-21T00:00:00Z","to":"2026-12-24T00:00:00Z"}""");
        IEnumerable<(int Day, string Result, double? Delay)> Of(int area) => rows.Where(r => (string)r["source"]! == "Door " + area)
            .Select(r => (((DateTimeOffset)r["expectedAt"]!).Day, ((string)r["result"]!)["reports.arming.".Length..], (double?)r["delay"])).OrderBy(r => r.Day);
        Of(1).ShouldBe([(21, "onTime", null), (22, "onTime", 1200), (23, "late", 7200)]);
        Of(2).ShouldBe([(21, "onTime", null), (22, "onTime", null), (23, "onTime", null)]);
        Of(3).ShouldBe([(21, "missed", null), (22, "missed", null), (23, "missed", null)]);

        Of(4).ShouldBe([(21, "onTime", null), (22, "onTime", null), (23, "missed", null)]);
        Of(5).ShouldBe([(21, "missed", null), (22, "missed", null), (23, "late", 3600)]);

        var unknown = R.Json("""{"range":{"relative":"yesterday"},"calendar":"nobody"}""").EnumerateObject().ToDictionary(m => m.Name, m => m.Value);
        (await All()["intrusion.arming"].ReadAsync(unknown, new ReportContext(new Reader(), "en", "UTC", R.Now, 10), R.Ct)).ShouldFailWith("reports.parameter.invalid");
    }

    [Fact]
    public async Task RPT_U_012_A_range_longer_than_the_journal_allows_is_read_in_parts()
    {
        for (var day = 1; day <= 80; day++)
        {
            _events.Journal.Add(E.Event("doorPosition.forced", R.Now.AddDays(-day), severity: Severity.Alarm));
        }

        var rows = await ReadAsync("events.list", range: """{"relative":"previousDays:90"}""");
        rows.Count.ShouldBe(80);
        rows.Select(r => (DateTimeOffset)r["time"]!).ShouldBeInOrder(Shouldly.SortDirection.Descending);
        _events.Lists.Count.ShouldBe(3);
        (await ReadAsync("events.list", range: """{"relative":"previousDays:90"}""", rows: 40)).Count.ShouldBe(40);
    }

    [Fact]
    public async Task RPT_U_005_Commands_are_counted_and_listed()
    {
        _commands.Rows.AddRange([
            FakeCommands.Row("doorMode.unlock", CommandHistoryState.Verified), FakeCommands.Row("doorMode.unlock", CommandHistoryState.Unverified, user: 8), FakeCommands.Row("doorMode.unlock", CommandHistoryState.Failed),
            FakeCommands.Row("armable.arm", CommandHistoryState.TimedOut, 2, reason: "=HYPERLINK(1)"),
        ]);
        const string Day = """{"relative":"previousHours:24"}""";
        (await ReadAsync("commands.stats", ""","groupBy":"command" """, Day)).Select(r => (r["command"], r["count"], r["failed"], r["unverified"])).ShouldBe([("capabilities.doorMode.commands.unlock.name", 3L, 1L, 1L), ("capabilities.armable.commands.arm.name", 1L, 1L, 0L)]);
        (await ReadAsync("commands.stats", ""","groupBy":"user" """, Day)).Select(r => (r["user"], r["count"])).ShouldBe([("Ana Lopez", 3L), ("Bilal Haddad", 1L)]);
        (await ReadAsync("commands.stats", range: Day)).ShouldHaveSingleItem()["count"].ShouldBe(4L);
        (await ReadAsync("commands.list", range: Day))[3].ShouldContainKeyAndValue("reason", "=HYPERLINK(1)");
        _commands.Asked.ShouldAllBe(a => !a.Mine);
    }

    private async Task<Result<DataSet>> SeriesAsync(string range, string period, string zone = "Europe/Paris", int[]? devices = null, Reader? reader = null, IHistoryWindow? window = null)
    {
        var ids = string.Join(',', (devices ?? [1, 2]).Select(d => $"\"{TestIds.Device(d).Value}\""));
        var arguments = R.Json($$"""{"range":{{range}},"devices":[{{ids}}],"property":"temperature.value","period":"{{period}}"}""").EnumerateObject().ToDictionary(m => m.Name, m => m.Value);
        return await new PropertySeriesSource(_series, _places, new FakeTypes(), window).ReadAsync(arguments, new ReportContext(reader ?? new Reader(), "en", zone, R.Now, 10), R.Ct);
    }

    [Fact]
    public async Task RPT_U_066_The_values_of_a_property_are_put_together_per_period_and_a_period_without_one_is_a_gap()
    {
        _places.Add(1, "Cold room");
        _places.Add(2, "Archive");

        // 21 December in Paris begins at 23:00 UTC of the 20th.
        static DateTimeOffset At(int day, int hour) => new(2026, 12, day, hour, 0, 0, TimeSpan.Zero);
        _series.Add(1, At(20, 22), -50, -50, -50, 9);
        _series.Add(1, At(20, 23), 2, 4, 6, 1);
        _series.Add(1, At(21, 12), 3, 8, 9, 3);
        _series.Add(1, At(23, 1), 0, 0, 0, 2);
        _series.Add(2, At(21, 5), 18, 19, 20, 4);

        const string Range = """{"from":"2026-12-20T23:00:00Z","to":"2026-12-23T23:00:00Z"}""";
        var set = (await SeriesAsync(Range, "day")).ShouldBeSuccess();
        set.Rows.Select(r => (((DateTimeOffset)r[0]!).ToUniversalTime(), r[1], r[3], r[4], r[5], r[6])).ShouldBe([
            (At(20, 23), "Cold room", 7.0, 2.0, 9.0, "°C"), (At(20, 23), "Archive", 19.0, 18.0, 20.0, "°C"), (At(22, 23), "Cold room", 0.0, 0.0, 0.0, "°C"),
        ]);
        set.Rows[0][2].ShouldBe("capabilities.temperature.properties.value.name");
        set.Periods.ShouldNotBeNull().Count.ShouldBe(3);
        set.BlockNotes.ShouldBe([new BlockNote("reports.notes.recordedMean", "mean")]);
        _series.Asked.ShouldAllBe(q => q.Bucket == TimeSpan.FromHours(1) && q.Path == FakeTypes.Temperature);

        // In a chart the day without a value is empty, not 0.
        var chart = new ChartBlock("c", R.Data("property.series"), ChartKind.Line, "period", ["mean"], "source");
        var model = ChartModel.Of(chart, set, n => n, new ValueFormatter("en", "Europe/Paris", new ReportTexts().For("en")));
        model.Series.Select(s => $"{s.Name}: {string.Join(' ', s.Values.Select(v => v is null ? "-" : v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))}").ShouldBe(["Cold room: 7 - 0", "Archive: 19 - -"], ignoreOrder: true);

        // The hour in which the range starts counts in whole, and in a zone with half hours the hour belongs to the day it starts in.
        (await SeriesAsync("""{"from":"2026-12-20T23:30:00Z","to":"2026-12-21T01:00:00Z"}""", "hour")).ShouldBeSuccess().Rows.ShouldHaveSingleItem()[3].ShouldBe(4.0);
        _series.Add(1, At(22, 18), 30, 30, 30, 1);
        (await SeriesAsync("""{"from":"2026-12-21T18:30:00Z","to":"2026-12-23T18:30:00Z"}""", "day", "Asia/Kolkata", [1])).ShouldBeSuccess().Rows
            .Select(r => (((DateTimeOffset)r[0]!).ToUniversalTime(), r[3])).ShouldBe([(new DateTimeOffset(2026, 12, 21, 18, 30, 0, TimeSpan.Zero), 30.0), (new DateTimeOffset(2026, 12, 22, 18, 30, 0, TimeSpan.Zero), 0.0)]);
    }

    [Fact]
    public async Task RPT_U_066_The_last_hours_are_read_from_the_values_themselves()
    {
        _places.Add(1, "Cold room");
        _series.Add(1, R.Now.AddHours(-4), 1, 1, 1, 1);
        _series.Add(1, R.Now.AddMinutes(-30), 5, 5, 5, 1);
        var set = (await SeriesAsync("""{"relative":"previousHours:6"}""", "day", devices: [1])).ShouldBeSuccess();
        set.Rows.ShouldHaveSingleItem()[3].ShouldBe(3.0);
        _series.Asked.Select(q => (q.From, q.To, q.Bucket)).ShouldBe([
            (R.Now.AddHours(-6), R.Now.AddHours(-3), TimeSpan.FromHours(1)), (R.Now.AddHours(-3), R.Now, TimeSpan.FromMinutes(30)),
        ]);
    }

    [Fact]
    public async Task RPT_U_066_A_device_whose_history_the_reader_may_not_see_is_left_out_without_its_name()
    {
        _places.Add(1, "Cold room");
        _places.Add(2, "Archive");
        _series.Add(1, R.Now.AddHours(-30), 1, 1, 1, 1);
        _series.Add(2, R.Now.AddHours(-30), 2, 2, 2, 1);
        const string Week = """{"relative":"previousDays:7"}""";
        var set = (await SeriesAsync(Week, "week", reader: new Reader { VisibleDevices = [TestIds.Device(1)] })).ShouldBeSuccess();
        set.Rows.ShouldAllBe(r => (string)r[1]! == "Cold room");
        set.BlockNotes.ShouldNotBeNull().Select(n => n.Key).ShouldBe(["reports.notes.hiddenDevices", "reports.notes.recordedMean"]);
        _series.Asked.ShouldAllBe(q => q.Device == TestIds.Device(1));

        // One that was removed reads the same: the report does not say which it is.
        var gone = (await SeriesAsync(Week, "week", devices: [1, 5])).ShouldBeSuccess();
        gone.BlockNotes.ShouldBe(set.BlockNotes);
        gone.Rows.Count.ShouldBe(set.Rows.Count);

        // Each block with this data says it, in the language of the reader.
        var data = R.Data("property.series", $$$"""{"range":"{{param.range}}","devices":["{{{TestIds.Device(1).Value}}}","{{{TestIds.Device(2).Value}}}"],"property":"temperature.value","period":"day"}""");
        var template = R.Template(new TableBlock("t", data), new ChartBlock("c", data, ChartKind.Line, "period", ["mean"], "source"), new KpiBlock("k", [new KpiItem(R.Text("Warmest"), data, "largest", Aggregate.Max)]));
        foreach (var (culture, note) in new[] { ("en", "Some of the chosen devices are not included."), ("fr", "Certains des équipements choisis ne sont pas inclus."), ("ar", "بعض الأجهزة المختارة غير مدرجة.") })
        {
            var html = new HtmlRenderer(new ReportTexts()).Render((await R.Executor([.. All().Values]).RunAsync(new ReportRequest(template, new Dictionary<string, JsonElement>(), culture, "Europe/Paris", 200),
                new Reader("operate.history.view") { VisibleDevices = [TestIds.Device(1)] }, R.Ct)).ShouldBeSuccess(), R.Ct);
            html.Split(note).Length.ShouldBe(4);
            html.ShouldNotContain("Archive");

            // The table and the chart show the mean and say what it is; the largest value needs no word.
            html.Split(Html.Encode(new ReportTexts().For(culture).Of("reports.notes.recordedMean"))).Length.ShouldBe(3);
        }

        var asked = _series.Asked.Count;
        (await SeriesAsync(Week, "week", window: new Window(R.Now.AddDays(-2)))).ShouldFailWith(HistoryWindows.Refused);
        _series.Asked.Count.ShouldBe(asked);
    }

    [Theory]
    [InlineData(0, "temperature.value", "/blocks/0/data/arguments/devices", "missing")]
    [InlineData(8, "temperature.value", null, null)]
    [InlineData(9, "temperature.value", "/blocks/0/data/arguments/devices", "too_many")]
    [InlineData(1, "temperature", "/blocks/0/data/arguments/property", "property")]
    [InlineData(1, "{{param.which}}", "/parameters/1/kind", "unknown")]
    public void RPT_U_066_One_to_eight_devices_and_one_property_are_chosen(int devices, string property, string? path, string? reason)
    {
        var ids = string.Join(',', Enumerable.Range(1, devices).Select(d => $"\"{TestIds.Device(d).Value}\""));
        var template = R.Template(new TableBlock("t", R.Data("property.series", $$$"""{"range":"{{param.range}}","devices":[{{{ids}}}],"property":"{{{property}}}","period":"day"}""")));
        if (property.StartsWith("{{", StringComparison.Ordinal))
        {
            template = template with { Parameters = [template.Parameters[0], new ReportParameter("which", ParameterKind.Property, R.Text("Which"))] };
        }

        var problems = new TemplateValidator(new DataSourceCatalogue(All().Values)).Validate(template);
        (problems.Count == 0 ? null : problems[0]).ShouldBe(path is null ? null : new TemplateProblem(path, reason!));
    }

    [Fact]
    public async Task RPT_U_067_The_persons_and_groups_chosen_are_the_only_ones_shown()
    {
        _alarms.StatsRows = _ => [Work(7, 12), Work(8, 3), Work(9, 1)];
        _commands.Rows.AddRange([FakeCommands.Row("doorMode.unlock", CommandHistoryState.Verified), FakeCommands.Row("doorMode.unlock", CommandHistoryState.Failed, user: 8), FakeCommands.Row("doorMode.lock", CommandHistoryState.Verified, user: 9)]);
        string Users(params int[] users) => $$""","users":[{{string.Join(',', users.Select(u => $"\"{TestIds.User(u).Value}\""))}}]""";
        string Group(params int[] members) => $$""","userGroups":["{{_groups.Add(R.Text("Night shift"), [.. members.Select(m => TestIds.User(m))])}}"]""";
        const string Day = """{"relative":"previousHours:24"}""";
        async Task<int> Shown(string people)
        {
            var operators = (await ReadAsync("operators.performance", people, Day)).Count;
            (await ReadAsync("commands.stats", people + ""","groupBy":"user" """, Day)).Count.ShouldBe(operators);
            (await ReadAsync("commands.list", people, Day)).Count.ShouldBe(operators);
            return operators;
        }

        (await Shown("")).ShouldBe(3);
        _commands.Issuers.ShouldBeNull();
        (await Shown(Users())).ShouldBe(3);
        (await Shown(Users(7))).ShouldBe(1);
        (await Shown(Group(8, 9))).ShouldBe(2);
        (await Shown(Users(7) + Group(7, 8))).ShouldBe(2);

        // A group that nobody is in, or that is gone, is nobody.
        (await Shown(Group())).ShouldBe(0);
        (await Shown($$""","userGroups":["{{Guid.CreateVersion7()}}"]""")).ShouldBe(0);

        static HistoryAlarmStatsRow Work(int user, long count) => new(null, null, null, null, null, null, TestIds.User(user).Value, count, count, count, 0, 30, 60, 90, 120, 240);
    }

    [Fact]
    public async Task RPT_U_067_Choosing_persons_makes_a_report_about_them()
    {
        const string Range = """ "range":"{{param.range}}" """;
        TableBlock Commands(string id, string more) => new(id, R.Data("commands.list", "{" + Range + more + "}"));
        var fixedOnes = R.Template(Commands("a", ""), Commands("b", $$""","users":["{{TestIds.User(7).Value}}"]"""), Commands("c", ""","userGroups":"{{param.team}}" """));
        var executor = R.Executor([.. All().Values]);
        new DataSourceCatalogue(All().Values).ByPerson(fixedOnes.Blocks).ShouldBe(["/blocks/1/data/arguments/users", "/blocks/2/data/arguments/userGroups"]);
        (await executor.ForbiddenSourceAsync(fixedOnes, new Reader("commands.viewAll"), R.Ct)).ShouldBe("reports.operators");
        (await executor.ForbiddenSourceAsync(fixedOnes, new Reader("reports.operators"), R.Ct)).ShouldBeNull();
        executor.SensitiveSources(fixedOnes).ShouldBe(["commands.list"]);
        executor.StaysInside(fixedOnes).ShouldBeTrue();
        executor.IsByPerson(R.Template(Commands("a", ""))).ShouldBeFalse();
    }

    private sealed record Window(DateTimeOffset? OldestShown) : IHistoryWindow;

    [Theory]
    [InlineData("std.alarmStatistics")]
    [InlineData("std.operatorPerformance")]
    [InlineData("std.deviceAvailability")]
    [InlineData("std.accessSummary")]
    [InlineData("std.intrusionSummary")]
    [InlineData("std.commandReport")]
    [InlineData("std.shiftReport")]
    [InlineData("std.auditReport")]
    public async Task RPT_U_026_Every_standard_template_is_the_reference(string key)
    {
        Site();
        var html = await RunAsync(key, "en");
        if (key != "std.alarmStatistics")
        {
            R.Golden(key + "-en.html", html);
        }
    }

    [Fact]
    public async Task RPT_U_071_The_audit_report_names_the_objects_for_who_reads_it()
    {
        _audit.Entries.Add(new AuditEntry(1, "main", 1, _noon, _noon, new AuditAction("config.published"), "config.published", AuditOutcome.Success, AuditSeverity.Normal, AuditActor.User(TestIds.User(7).Value, "Ana Lopez"),
            [new AuditObjectRef("registry.device", TestIds.Device(1).Value, "Door 1"), new AuditObjectRef("alarms.rule", TestIds.Device(2).Value, "Door forced") { Deleted = true }, new AuditObjectRef("files.file", TestIds.Device(3).Value)],
            null, null, null));

        (await ReadAsync("audit.list")).ShouldHaveSingleItem()["object"].ShouldBe("Door 1, Door forced (deleted), files.file");

        _audit.Asked!.Reader.ShouldBe(new AuditReader(new Reader().UserId.Value, "en"));
    }

    [Fact]
    public async Task RPT_U_027_The_standard_templates_have_all_their_texts_in_each_language()
    {
        Site();
        TemplateStore.Standard.Count.ShouldBe(8);
        foreach (var template in TemplateStore.Standard)
        {
            foreach (var text in Texts(template))
            {
                text.Translations.Keys.ShouldBe(["fr", "ar"], ignoreOrder: true, $"{template.Key}: {text.Default}");
                text.Translations["ar"].ShouldNotBe(text.Default);
            }

            foreach (var culture in new[] { "fr", "ar" })
            {
                // No word of the English texts of the module is left.
                var html = await RunAsync(template.Key, culture);
                html.ShouldNotContain("Period before");
                html.ShouldNotContain("Show the numbers");
            }
        }

        static IEnumerable<Kernel.Text.LocalizedName> Texts(ReportTemplate t) => new[] { t.Name, t.Description! }.Concat(t.Parameters.Select(p => p.Label)).Concat(t.Blocks.SelectMany(b => b switch
        {
            KpiBlock kpi => kpi.Items.Select(i => i.Label),
            TableBlock table => [table.Title!],
            ChartBlock chart => [chart.Title!],
            _ => [],
        }));
    }

    private async Task<string> RunAsync(string key, string culture)
    {
        var template = TemplateStore.Standard.Single(t => t.Key == key);
        var catalogue = new DataSourceCatalogue(All().Values);
        var validator = new TemplateValidator(catalogue);
        validator.Validate(template).ShouldBeEmpty(key);
        var executor = new ReportExecutor(catalogue, validator, _locations, new ReportTexts(), new TestClock(R.Now));
        var parameters = template.Parameters.Any(p => p.Name == "calendar") ? new Dictionary<string, JsonElement> { ["calendar"] = R.Json("\"opening\"") } : [];
        var data = (await executor.RunAsync(new ReportRequest(template, parameters, culture, "Europe/Paris", 200),
            new Reader("alarms.view", "operate.events.view", "reports.operators", "admin.audit.view"), R.Ct)).ShouldBeSuccess();
        return new HtmlRenderer(new ReportTexts()).Render(data, R.Ct);
    }

    /// <summary>A small site with something in every source.</summary>
    private void Site()
    {
        _alarms.StatsRows = q => q.GroupBy.Contains(HistoryAlarmGroup.AcknowledgedBy)
            ? [new(null, null, null, null, null, null, TestIds.User(7).Value, 12, 12, 11, 1, 41, 90, 300, 600, 900), new(null, null, null, null, null, null, TestIds.User(8).Value, 5, 5, 5, 0, 75, 200, 240, 700, 950)]
            : [new(null, null, null, null, null, null, null, 21, 17, 16, 1, 51, 120, 300, 630, 930)];
        _alarms.Alarms.Clear();
        for (var i = 0; i < 4; i++)
        {
            _alarms.Alarms.Add(new AlarmHistoryRow(TestIds.Device(90 + i).Value, R.Now.AddMinutes(-40 * (i + 1)), TestIds.User(1).Value, "door.forced", 1, TestIds.Device(i + 1).Value, "Door " + (i + 1), Places.NorthFloor.Value, null,
                i == 0 ? AlarmHistoryState.Active : AlarmHistoryState.Closed, 50, 50 + (i * 200), 1, R.Now, i == 0 ? null : R.Now.AddMinutes((-40 * (i + 1)) + 2), i == 0 ? null : TestIds.User(7).Value, null, null, null,
                i == 2 ? "Checked, door <closed>." : null, 0, null));
        }

        _events.Rows =
        [
            .. Enumerable.Range(0, 7).SelectMany(d => new HistoryEventStatsRow[]
            {
                new(R.Now.Date.AddDays(-7 + d).AddHours(-1), "accessEvents.granted", null, null, Places.NorthFloor.Value, 120 + (d * 13 % 40), TestIds.Device(1 + (d % 2)).Value, "Door " + (1 + (d % 2))),
                new(R.Now.Date.AddDays(-7 + d).AddHours(-1), "accessEvents.denied", null, null, Places.NorthFloor.Value, 4 + (d % 3), TestIds.Device(1 + (d % 2)).Value, "Door " + (1 + (d % 2))),
            }),
        ];
        _events.Journal.Clear();
        _events.Journal.AddRange([
            E.Event("accessEvents.denied", _noon, 1, Severity.Warning, payload: [("reason", "expired"), ("holderName", "•••")]), E.Event("accessEvents.denied", _noon.AddMinutes(7), 2, Severity.Warning, payload: [("reason", "noRights")]),
            E.Event("health.wentOffline", _noon, 3, Severity.Offline, EventCategory.Health, "events.x.title"), E.Event("health.cameOnline", _noon.AddMinutes(95), 3, category: EventCategory.Health),
            E.Event("health.faultRaised", _noon, 4, Severity.Fault, EventCategory.Health), E.Event("armable.armed", _noon.AddHours(5), 5), E.Event("armable.disarmed", _noon.AddHours(-5), 5),
            E.Event("operator.note", R.Now.AddHours(-3), 1, category: EventCategory.Operator, payload: [("text", "Guard sent to door 1.\nAll <fine>.")]), E.Event("doorPosition.forced", R.Now.AddHours(-2), 2, Severity.Alarm),
        ]);
        _commands.Rows.Clear();
        _commands.Rows.AddRange([
            FakeCommands.Row("doorMode.unlock", CommandHistoryState.Verified, minutes: 2000), FakeCommands.Row("doorMode.unlock", CommandHistoryState.Unverified, user: 8, minutes: 2100),
            FakeCommands.Row("armable.arm", CommandHistoryState.Failed, 2, reason: "End of the day", minutes: 2200),
        ]);
        _audit.Entries.Clear();
        _audit.Entries.Add(new AuditEntry(1, "main", 1, _noon, _noon, new AuditAction("config.published"), "Configuration published", AuditOutcome.Success, AuditSeverity.Normal, AuditActor.User(TestIds.User(7).Value, "Ana Lopez"),
            [new AuditObjectRef("config.version", null, "Version 12")], "New door", null, null));
        _maintenance.Periods.Clear();
        _maintenance.Periods.Add(new MaintenancePeriod(TestIds.Device(80).Value, MaintenanceScope.OfLocations([Places.NorthFloor]), "Cabling", TestIds.User(8), _noon, _noon.AddHours(4), true, MaintenanceNotificationMode.Continue, false, null,
            _noon.AddHours(2), TestIds.User(8), MaintenanceEndReason.Manual, 2));
    }
}
