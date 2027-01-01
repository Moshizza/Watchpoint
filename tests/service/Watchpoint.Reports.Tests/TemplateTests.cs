using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Storage;
using Xunit;

namespace Watchpoint.Reports.Tests;

/// <summary>Templates and parameters (spec RPT §4, §6.1).</summary>
public sealed class TemplateTests
{
    private static readonly TemplateValidator _validator = new(new DataSourceCatalogue([new FakeSource("test", R.Columns)]));

    private static IEnumerable<string> Problems(ReportTemplate template) => _validator.Validate(template).Select(p => p.Path + " " + p.Reason);

    private static TableBlock Table(string id = "t", string arguments = """{"range":"{{param.range}}"}""", string source = "test") => new(id, R.Data(source, arguments));

    [Fact]
    public void RPT_U_001_A_template_is_checked_against_the_catalogue()
    {
        Problems(R.Template(Table(), new TitleBlock("h", R.Text("{{site.name}} {{param.note}} {{range.from}}")), new PageBreakBlock("p"))).ShouldBeEmpty();

        // Sources and arguments.
        Problems(R.Template(Table(source: "sql"))).ShouldBe(["/blocks/0/data/source source_unknown"]);
        Problems(R.Template(Table(arguments: "{}"))).ShouldBe(["/blocks/0/data/arguments/range missing"]);
        Problems(R.Template(Table(arguments: """{"range":"{{param.range}}","where":"1=1"}"""))).ShouldBe(["/blocks/0/data/arguments/where argument_unknown"]);
        Problems(R.Template(Table(arguments: """{"range":"{{param.range}}","by":"c"}"""))).ShouldBe(["/blocks/0/data/arguments/by option_unknown"]);
        Problems(R.Template(Table(arguments: """{"range":"{{param.other}}"}"""))).ShouldBe(["/blocks/0/data/arguments/range parameter_unknown:other"]);
        Problems(R.Template(Table(arguments: """{"range":"{{param.note}}"}"""))).ShouldBe(["/blocks/0/data/arguments/range parameter_kind"]);
        Problems(R.Template(Table(arguments: """{"range":{"relative":"previousDays:400"}}"""))).ShouldBe(["/blocks/0/data/arguments/range range"]);
        Problems(R.Template(Table(arguments: """{"range":"{{param.range}}","locations":["here"]}"""))).ShouldBe(["/blocks/0/data/arguments/locations ids"]);

        // Columns: they exist, and numbers are needed where something is measured.
        Problems(R.Template(Table() with { Columns = [new("source"), new("secret")], Totals = ["source"] })).ShouldBe(["/blocks/0/columns/1/name column_unknown", "/blocks/0/totals/0 column_not_numeric"]);
        Problems(R.Template(new ChartBlock("c", R.Data(), ChartKind.Line, "nowhere", ["band", "raised"], "source")))
            .ShouldBe(["/blocks/0/x column_unknown", "/blocks/0/series/0 column_not_numeric", "/blocks/0/series one_only"]);
        Problems(R.Template(new ChartBlock("c", R.Data(), ChartKind.Heatmap, "period", ["raised"]))).ShouldBe(["/blocks/0/splitBy missing"]);
        Problems(R.Template(new KpiBlock("k", [new(R.Text("Alarms"), R.Data(), "band")]))).ShouldBe(["/blocks/0/items/0/column column_not_numeric"]);

        // Texts, ids, depth, size.
        Problems(R.Template(new TextBlock("t", R.Text("{{param.nobody}} {{secrets.key}}")))).ShouldBe(["/blocks/0/markdown parameter_unknown:nobody", "/blocks/0/markdown placeholder_unknown:secrets.key"]);
        Problems(R.Template(Table(), Table())).ShouldBe(["/blocks/1/id duplicate"]);
        ReportBlock Nest(int depth) => depth == 0 ? Table() : new GroupBlock("g" + depth, R.Data(), "source", [Nest(depth - 1)]);
        Problems(R.Template(Nest(2))).ShouldBeEmpty();
        Problems(R.Template(Nest(3))).ShouldBe(["/blocks/0/blocks/0/blocks/0/blocks too_deep"]);
        Problems(R.Template([.. Enumerable.Range(0, 101).Select(i => new PageBreakBlock("p" + i))])).ShouldBe(["/blocks too_many"]);
        Problems(R.Template()).ShouldBe(["/blocks missing"]);
        Problems(R.Template(Table()) with { Key = "../x" }).ShouldBe(["/key format"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"key":"a","blocks":[null,{"type":"table","id":"t"},{"type":"kpi","id":"k","items":[{}]},{"type":"group","id":"g"},{"type":"chart","id":"c"},{"type":"text","id":"x"}]}""")]
    [InlineData("""{"parameters":[null,{"name":"a"}],"blocks":[{"id":"t","type":"title"}],"page":null}""")]
    public void RPT_U_001_A_document_with_holes_gives_problems_not_an_exception(string json) =>
        _validator.Validate(JsonSerializer.Deserialize(json, ReportJson.Template)).ShouldNotBeEmpty();

    [Fact]
    public void RPT_U_002_Parameters_are_given_or_default_and_checked()
    {
        var template = R.Template(Table()) with
        {
            Parameters =
            [
                new("range", ParameterKind.TimeRange, R.Text("Period"), R.Json("""{"relative":"yesterday"}"""), Required: true), new("who", ParameterKind.Users, R.Text("Users"), Required: true),
                new("level", ParameterKind.Priority, R.Text("Priority")), new("mode", ParameterKind.Enum, R.Text("Mode"), Options: ["x", "y"]),
            ],
        };
        var zone = NodaTime.DateTimeZoneProviders.Tzdb["Europe/Paris"];
        Watchpoint.Kernel.Results.Result<IReadOnlyDictionary<string, JsonElement>> Resolve(string json) =>
            ParameterResolver.Resolve(template, R.Json(json).EnumerateObject().ToDictionary(m => m.Name, m => m.Value), R.Now, zone, new OpeningHours());

        var id = Guid.CreateVersion7();
        var values = Resolve($$"""{"who":["{{id}}"],"level":100}""").ShouldBeSuccess();
        values.Keys.ShouldBe(["range", "who", "level"], ignoreOrder: true);
        values["range"].GetProperty("from").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 12, 22, 23, 0, 0, TimeSpan.Zero));
        values["range"].GetProperty("to").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 12, 23, 23, 0, 0, TimeSpan.Zero));

        foreach (var (json, reason) in new[]
        {
            ("{}", "missing"), ("""{"who":"me"}""", "ids"), ("""{"who":[],"level":0}""", "priority"), ("""{"who":[],"mode":"z"}""", "option_unknown"), ("""{"who":[],"sql":"x"}""", "unknown"),
            ("""{"who":[],"range":{"from":"2026-02-01T00:00:00Z","to":"2026-01-01T00:00:00Z"}}""", "range"), ("""{"who":[],"range":{"relative":"previousDays:0"}}""", "range"),
        })
        {
            Resolve(json).ShouldFailWith("reports.parameter.invalid").Args["reason"].ShouldBe(reason, json);
        }
    }

    [Theory]
    [InlineData("previousDays:2", "2026-10-26T12:00:00Z", "2026-10-23T22:00:00Z", "2026-10-25T23:00:00Z")] // 25 October has 25 hours.
    [InlineData("previousWeek", "2026-12-24T12:00:00Z", "2026-12-13T23:00:00Z", "2026-12-20T23:00:00Z")]
    [InlineData("previousMonth", "2026-11-05T12:00:00Z", "2026-09-30T22:00:00Z", "2026-10-31T23:00:00Z")]
    [InlineData("previousQuarter", "2026-02-05T12:00:00Z", "2025-09-30T22:00:00Z", "2025-12-31T23:00:00Z")]
    [InlineData("previousYear", "2026-12-24T12:00:00Z", "2024-12-31T23:00:00Z", "2025-12-31T23:00:00Z")]
    [InlineData("monthToDate", "2026-12-24T12:00:00Z", "2026-11-30T23:00:00Z", "2026-12-24T12:00:00Z")]
    [InlineData("previousHours:3", "2026-12-24T12:00:00Z", "2026-12-24T09:00:00Z", "2026-12-24T12:00:00Z")]
    public void RPT_U_002_Relative_ranges_are_whole_local_days(string relative, string now, string from, string to)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        ReportRange.Parse(R.Json($$"""{"relative":"{{relative}}"}""")).ShouldNotBeNull().Resolve(DateTimeOffset.Parse(now, culture), NodaTime.DateTimeZoneProviders.Tzdb["Europe/Paris"], null)
            .ShouldBe((DateTimeOffset.Parse(from, culture), DateTimeOffset.Parse(to, culture)));
    }

    [Theory]
    [InlineData("today", "2026-10-25T12:00:00Z", "2026-10-24T22:00:00Z", "2026-10-25T12:00:00Z")]
    [InlineData("yesterday", "2026-10-26T12:00:00Z", "2026-10-24T22:00:00Z", "2026-10-25T23:00:00Z")] // 25 hours.
    [InlineData("yesterday", "2026-03-30T12:00:00Z", "2026-03-28T23:00:00Z", "2026-03-29T22:00:00Z")] // 23 hours.
    [InlineData("previousHours:24", "2026-10-25T12:00:00Z", "2026-10-24T12:00:00Z", "2026-10-25T12:00:00Z")]
    [InlineData("previousCalendarPeriod:opening", "2026-12-24T18:00:00Z", "2026-12-24T08:00:00Z", "2026-12-24T18:00:00Z")] // At its end.
    [InlineData("previousCalendarPeriod:opening", "2026-12-24T17:59:59Z", "2026-12-23T08:00:00Z", "2026-12-23T18:00:00Z")]
    [InlineData("previousCalendarPeriod:opening", "2026-12-25T03:00:00Z", "2026-12-24T08:00:00Z", "2026-12-24T18:00:00Z")]
    public void RPT_U_031_RPT_U_032_Ranges_of_schedules(string relative, string now, string from, string to)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        ReportRange.Parse(R.Json($$"""{"relative":"{{relative}}"}""")).ShouldNotBeNull()
            .Resolve(DateTimeOffset.Parse(now, culture), NodaTime.DateTimeZoneProviders.Tzdb["Europe/Paris"], new OpeningHours()).ShouldBe((DateTimeOffset.Parse(from, culture), DateTimeOffset.Parse(to, culture)));
    }

    [Fact]
    public void RPT_U_032_A_calendar_without_a_period_is_said_and_a_template_does_not_name_one()
    {
        var zone = NodaTime.DateTimeZoneProviders.Tzdb["Europe/Paris"];
        var template = R.Template(Table());
        Dictionary<string, JsonElement> Range(string calendar) => new() { ["range"] = R.Json($$"""{"relative":"previousCalendarPeriod:{{calendar}}"}""") };
        ParameterResolver.Resolve(template, Range("opening"), R.Now, zone, new OpeningHours()).ShouldBeSuccess();
        foreach (var (calendar, hours, reason) in new[] { ("gone", new OpeningHours(), "no_period"), ("opening", null, "no_period"), ("No key", new OpeningHours(), "range") })
        {
            ParameterResolver.Resolve(template, Range(calendar), R.Now, zone, hours).ShouldFailWith("reports.parameter.invalid").Args["reason"].ShouldBe(reason);
        }

        // Open without an end: no period has ended.
        ReportRange.Parse(Range("opening")["range"])!.Resolve(R.Now, zone, new AlwaysOpen()).ShouldBeNull();
        var withDefault = template with { Parameters = [template.Parameters[0] with { Default = Range("opening")["range"] }, template.Parameters[1]] };
        _validator.Validate(withDefault).ShouldHaveSingleItem().Reason.ShouldBe("calendar");
        _validator.Validate(R.Template(new TableBlock("t", R.Data(arguments: """{"range":{"relative":"previousCalendarPeriod:opening"}}""")))).ShouldHaveSingleItem().Reason.ShouldBe("calendar");
    }

    [Fact]
    public void RPT_U_001_The_stored_form_reads_back_whatever_the_order_of_its_members()
    {
        var template = R.Template(new GroupBlock("g", R.Data(), "source", [Table(), new ChartBlock("c", R.Data(), ChartKind.StackedBar, "period", ["raised"], "band")]));
        var json = JsonSerializer.Serialize(template, ReportJson.Template);
        json.ShouldContain("\"type\":\"group\"");
        json.ShouldContain("\"kind\":\"stackedBar\"", Case.Sensitive);
        var again = JsonSerializer.Deserialize(json, ReportJson.Template)!;
        JsonSerializer.Serialize(again, ReportJson.Template).ShouldBe(json);
        JsonSerializer.Deserialize("""{"key":"a","blocks":[{"id":"p","type":"pageBreak"}]}""", ReportJson.Template)!.Blocks[0].ShouldBeOfType<PageBreakBlock>();
    }

    [Fact]
    public void RPT_U_030_The_standard_templates_have_their_own_keys() =>
        TemplateStore.Standard.Select(t => t.Key).ShouldAllBe(k => k.StartsWith("std."));
}

internal sealed class AlwaysOpen : Watchpoint.Reports.Contracts.IOpeningHours
{
    public IReadOnlyList<Watchpoint.Reports.Contracts.ReportCalendar> Calendars => [];

    public IReadOnlyList<OpenPeriod>? PeriodsOf(string calendar, DateTimeOffset after, DateTimeOffset before) => [new(after, before)];

    public DateTimeOffset? NextEdge(string calendar, PeriodEdge edge, DateTimeOffset after) => null;
}
