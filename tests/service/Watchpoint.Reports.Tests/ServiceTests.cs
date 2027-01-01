using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Configuration;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Providers;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Time;
using Xunit;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Reports.Tests;

/// <summary>Templates of the site and previews (spec RPT §4, §6.1).</summary>
public sealed class ServiceTests : IDisposable
{
    private static readonly Dictionary<string, JsonElement> _none = [];

    private readonly FakeSource _stats = new("test", R.Columns, "alarms.view") { Rows = [.. Enumerable.Range(0, 300).Select(i => new object?[] { null, "Door " + i, null, 1L, 1L, null })] };
    private readonly MemoryTemplates _db = new();
    private readonly TestClock _clock = new(R.Now);
    private readonly FakeAudit _audit = new();
    private readonly Rights _rights = new();
    private readonly TemplateStore _store;
    private readonly ReportService _service;
    private readonly ReportTemplateObjectType _type;

    public ServiceTests()
    {
        _store = new TemplateStore(_db);
        var catalogue = new DataSourceCatalogue([_stats]);
        _service = new ReportService(_store, R.Executor([_stats], _clock), new HtmlRenderer(new ReportTexts()), _clock, AuditOf(_stats));
        _type = new ReportTemplateObjectType(_store, new TemplateValidator(catalogue), catalogue, _rights);
    }

    private ReportAudit AuditOf(params IReportDataSource[] sources) => new(R.Executor(sources), _audit, new FakeUserNames((TestIds.User(1), "Ana Lopez")));

    private static ReportTemplate Doors => R.Template(new TableBlock("t", R.Data()));

    public void Dispose()
    {
        _service.Dispose();
        _store.Dispose();
        _db.Dispose();
    }

    private static JsonElement Json(ReportTemplate template) => JsonSerializer.SerializeToElement(template, ReportJson.Template);

    private static DraftEntry Entry(Guid id, ReportTemplate? template, EntryOperation operation = EntryOperation.Create) =>
        new(Guid.CreateVersion7(), new ConfigObjectRef(ReportTemplateObjectType.TypeName, id), operation, null, template is null ? null : Json(template), R.Now);

    [Fact]
    public void RPT_U_081_A_template_in_the_old_spelling_is_read_and_comes_back_in_the_one_of_the_API()
    {
        var now = Json(Doors).GetRawText();
        var old = now.Replace("\"a4\"", "\"A4\"", StringComparison.Ordinal).Replace("\"portrait\"", "\"Portrait\"", StringComparison.Ordinal).Replace("\"timeRange\"", "\"TimeRange\"", StringComparison.Ordinal);
        old.ShouldNotBe(now);
        _type.Respell(JsonDocument.Parse(old).RootElement).GetRawText().ShouldBe(now);
    }

    private async Task<IEnumerable<string>> ProblemsAsync(DraftEntry entry, params DraftEntry[] others) =>
        (await _type.ValidateAsync(entry, new Draft([entry, .. others]), R.Ct)).Select(p => $"{p.Code} {p.Path} {p.Args["reason"]}");

    [Fact]
    public async Task RPT_U_060_A_template_is_previewed_before_it_is_saved_with_the_rights_of_its_author()
    {
        async Task<Watchpoint.Kernel.Results.Result<string>> Preview(ReportTemplate? template, params string[] rights) =>
            await _service.PreviewAsync(template, _none, "en", "UTC", new Reader(rights) { UserId = TestIds.User(1) }, R.Ct);
        var html = (await Preview(R.Template(new TitleBlock("a", R.Text("<img src=x onerror=alert(1)>")), new TextBlock("b", R.Text("<script>alert(2)</script>")), new TableBlock("t", R.Data())), "alarms.view")).ShouldBeSuccess();
        html.ShouldContain("Door 1<");
        html.ShouldContain("&lt;img src=x onerror=alert(1)&gt;");
        html.ShouldNotContain("<img");
        html.ShouldNotContain("<script");

        (await Preview(Doors)).ShouldFailWith("reports.datasource.forbidden");
        var invalid = (await Preview(R.Template(new TextBlock("t", R.Text("{{param.nobody}}"))), "alarms.view")).ShouldFailWith("reports.template.invalid");
        (invalid.Args["path"], invalid.Args["reason"], invalid.Args["name"]).ShouldBe(("/blocks/0/markdown", "parameter_unknown", "nobody"));
        (await Preview(null, "alarms.view")).ShouldFailWith("reports.template.invalid");

        _db.Add(TestIds.User(50).Value, Doors);
        await _store.LoadAsync(R.Ct);
        (await _service.DocumentsAsync(R.Ct)).Select(t => t.Template.Key).Take(2).ShouldBe(["site.test", "std.accessSummary"]);
        (await _service.DocumentAsync(TestIds.User(50).Value.ToString(), R.Ct)).ShouldBeSuccess().Template.Key.ShouldBe("site.test");
        (await _service.DocumentAsync("std.shiftReport", R.Ct)).ShouldBeSuccess().Standard.ShouldBeTrue();
        (await _service.DocumentAsync("std.none", R.Ct)).ShouldFailWith("reports.template.not_found");
    }

    [Fact]
    public async Task RPT_U_028_A_preview_shows_at_most_200_rows()
    {
        _db.Add(TestIds.User(50).Value, Doors);
        var html = (await _service.PreviewAsync("site.test", _none, "fr-CA", "Europe/Paris", new Reader("alarms.view"), R.Ct)).ShouldBeSuccess();
        html.ShouldContain("lang=\"fr\"");
        html.ShouldContain("Door 199<");
        html.ShouldNotContain("Door 200<");
        html.ShouldContain("Seules les 200 premières lignes sont affichées.");
        (await _service.PreviewAsync("site.none", _none, "en", "UTC", new Reader("alarms.view"), R.Ct)).ShouldFailWith("reports.template.not_found");
        (await _service.PreviewAsync("site.test", _none, "en", "Europe/Nowhere", new Reader("alarms.view"), R.Ct)).ShouldFailWith("reports.parameter.invalid");
    }

    [Fact]
    public async Task RPT_U_011_A_person_sees_the_reports_whose_sources_they_may_all_use()
    {
        _db.Add(TestIds.User(50).Value, Doors);
        (await _service.ListAsync(new Reader("alarms.view"), R.Ct)).Select(t => t.Template.Key).ShouldContain("site.test");
        (await _service.ListAsync(new Reader(), R.Ct)).Select(t => t.Template.Key).ShouldNotContain("site.test");
        (await _service.GetAsync("site.test", new Reader(), R.Ct)).ShouldFailWith("reports.datasource.forbidden");
    }

    [Fact]
    public async Task RPT_U_013_One_time_limit_covers_the_wait_and_the_work_and_a_person_has_one_preview_at_a_time()
    {
        _db.Add(TestIds.User(50).Value, Doors);
        var asked = new TaskCompletionSource();
        _stats.Answer = R.Never(asked);
        Task<Watchpoint.Kernel.Results.Result<string>> Preview(int user) => _service.PreviewAsync("site.test", _none, "en", "UTC", new Reader("alarms.view") { UserId = TestIds.User(user) }, R.Ct);

        var first = Preview(1);
        await asked.Task.WaitAsync(R.Ct);
        (await Preview(1)).ShouldFailWith("reports.busy");
        var others = Enumerable.Range(2, 3).Select(Preview).ToList();
        _stats.MostAtOnce.ShouldBeLessThanOrEqualTo(ReportService.MaxPreviews);
        _clock.Advance(_service.PreviewTimeout);
        foreach (var preview in others.Prepend(first))
        {
            (await preview).ShouldFailWith("reports.timeout");
        }

        // All places are free again.
        _stats.Answer = null;
        (await Preview(1)).ShouldBeSuccess();
        (await Preview(2)).ShouldBeSuccess();
    }

    [Fact]
    public async Task RPT_U_025_A_report_about_named_people_is_audited_before_it_is_shown()
    {
        var sensitive = new FakeSource("people", R.Columns, sensitive: true);
        using var service = new ReportService(_store, R.Executor([_stats, sensitive], _clock), new HtmlRenderer(new ReportTexts()), _clock, AuditOf(_stats, sensitive));
        var id = Guid.CreateVersion7();
        _db.Add(id, R.Template(new TableBlock("t", R.Data()), new GroupBlock("g", R.Data(), "source", [new TableBlock("p", R.Data("people"))])) with { Key = "site.people" });
        _db.Add(Guid.CreateVersion7(), Doors);
        (await service.PreviewAsync("site.test", _none, "en", "UTC", new Reader("alarms.view"), R.Ct)).ShouldBeSuccess();
        _audit.Written.ShouldBeEmpty();

        (await service.PreviewAsync("site.people", _none, "en", "UTC", new Reader("alarms.view"), R.Ct)).ShouldBeSuccess();
        var record = _audit.Written.ShouldHaveSingleItem();
        (record.Action.Value, record.Actor.Id, record.Actor.DisplayName, record.Severity).ShouldBe(("reports.run", TestIds.User(1).Value, "Ana Lopez", Audit.Contracts.AuditSeverity.Sensitive));
        record.Objects.ShouldHaveSingleItem().Id.ShouldBe(id);
        record.Details!.Value.GetProperty("sources").EnumerateArray().Select(s => s.GetString()).ShouldBe(["people"]);

        // No record, no report.
        _audit.Failure = new InvalidOperationException("no audit");
        await Should.ThrowAsync<InvalidOperationException>(service.PreviewAsync("site.people", _none, "en", "UTC", new Reader("alarms.view"), R.Ct));
    }

    [Fact]
    public async Task RPT_U_030_A_template_of_a_draft_is_checked()
    {
        var (own, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        (await ProblemsAsync(Entry(own, Doors))).ShouldBeEmpty();
        (await ProblemsAsync(Entry(own, Doors with { Key = "std.mine" }))).ShouldBe(["reports.template.invalid /key standard"]);
        (await ProblemsAsync(Entry(own, R.Template(new TableBlock("t", R.Data("sql")))))).ShouldBe(["reports.template.invalid /blocks/0/data/source source_unknown"]);
        (await ProblemsAsync(Entry(own, null))).ShouldHaveSingleItem().ShouldContain("content_invalid");
        (await ProblemsAsync(Entry(own, null) with { Content = R.Json("""{"key":"a","html":"<b>"}""") })).ShouldHaveSingleItem().ShouldContain("content_invalid");
        (await ProblemsAsync(Entry(own, null, EntryOperation.Delete))).ShouldBeEmpty();

        // The key is free: live, in the draft, and with what the draft changes.
        (await ProblemsAsync(Entry(own, Doors), Entry(other, Doors))).ShouldBe(["reports.template.invalid /key duplicate"]);
        _db.Add(other, Doors);
        await _store.LoadAsync(R.Ct);
        (await ProblemsAsync(Entry(own, Doors))).ShouldBe(["reports.template.invalid /key duplicate"]);
        (await ProblemsAsync(Entry(other, Doors, EntryOperation.Update))).ShouldBeEmpty();
        (await ProblemsAsync(Entry(own, Doors), Entry(other, null, EntryOperation.Delete))).ShouldBeEmpty();
        (await ProblemsAsync(Entry(own, Doors), Entry(other, Doors with { Key = "site.old" }, EntryOperation.Update))).ShouldBeEmpty();
    }

    [Fact]
    public async Task RPT_U_030_Who_may_not_see_the_work_of_the_operators_makes_no_template_by_person()
    {
        var alarms = new AlarmListSource(new FakeAlarms(), new LocationNames(new Places()), new FakeUserNames());
        var catalogue = new DataSourceCatalogue([alarms]);
        var type = new ReportTemplateObjectType(_store, new TemplateValidator(catalogue), catalogue, _rights);
        var data = R.Data("alarms.list");
        var byPerson = R.Template(new TableBlock("t", data), new ChartBlock("a", data, ChartKind.Bar, "acknowledgedBy", ["timeToAcknowledge"]), new ChartBlock("b", data, ChartKind.StackedBar, "rule", ["timeToAcknowledge"], "closedBy"),
            new GroupBlock("g", data, "rule", [new GroupBlock("h", data, "acknowledgedBy", [new TableBlock("u", data)])]));
        async Task<IEnumerable<string?>> Paths(ReportTemplate template, Watchpoint.Kernel.Ids.UserId? actor)
        {
            var entry = Entry(Guid.CreateVersion7(), template);
            return (await type.ValidateAsync(entry, new Draft([entry], actor), R.Ct)).Where(p => (string?)p.Args["reason"] == "needs_operators").Select(p => p.Path);
        }

        string[] all = ["/blocks/1/x", "/blocks/2/splitBy", "/blocks/3/blocks/0/by"];
        (await Paths(byPerson, TestIds.User(1))).ShouldBe(all);
        (await Paths(byPerson, null)).ShouldBe(all);
        _rights.Operators.Add(TestIds.User(1));
        (await Paths(byPerson, TestIds.User(1))).ShouldBeEmpty();

        // The names in a table are what the history shows; and the run looks again, and is audited.
        (await Paths(R.Template(new TableBlock("t", data)), null)).ShouldBeEmpty();
        var executor = R.Executor([alarms]);
        (await executor.ForbiddenSourceAsync(byPerson, new Reader("alarms.view"), R.Ct)).ShouldBe("reports.operators");
        (await executor.ForbiddenSourceAsync(byPerson, new Reader("alarms.view", "reports.operators"), R.Ct)).ShouldBeNull();
        (await executor.ForbiddenSourceAsync(R.Template(new TableBlock("t", data)), new Reader("alarms.view"), R.Ct)).ShouldBeNull();
        // Numbers per user of the commands are the same, also when a parameter chooses the groups.
        var commands = new CommandStatsSource(new FakeCommands(), new FakeUserNames());
        catalogue = new DataSourceCatalogue([commands]);
        type = new ReportTemplateObjectType(_store, new TemplateValidator(catalogue), catalogue, _rights);
        DataBinding By(string group) => R.Data("commands.stats", "{\"range\":\"{{param.range}}\"," + group + "}");
        var perUser = R.Template(new TableBlock("t", By("\"groupBy\":\"user\"")), new ChartBlock("c", By("\"groupBy\":\"command\",\"thenBy\":\"user\""), ChartKind.StackedBar, "command", ["count"], "user"),
            new KpiBlock("k", [new KpiItem(R.Text("Commands"), By("\"groupBy\":\"user\""), "count")]), new TableBlock("u", By("\"groupBy\":\"{{param.group}}\"")));
        catalogue.ByPerson(perUser.Blocks).ShouldBe(["/blocks/0/data/arguments/groupBy", "/blocks/1/data/arguments/thenBy", "/blocks/1/splitBy", "/blocks/2/items/0/data/arguments/groupBy", "/blocks/3/data/arguments/groupBy"]);
        (await Paths(perUser, null)).Count().ShouldBe(5);
        catalogue.ByPerson(R.Template(new TableBlock("t", By("\"groupBy\":\"command\""))).Blocks).ShouldBeEmpty();
        (await R.Executor([commands]).ForbiddenSourceAsync(perUser, new Reader("commands.viewAll"), R.Ct)).ShouldBe("reports.operators");

        executor.SensitiveSources(byPerson).ShouldBe(["alarms.list"]);
        executor.SensitiveSources(R.Template(new TableBlock("t", data))).ShouldBeEmpty();
    }

    [Fact]
    public async Task RPT_U_030_The_object_type_lists_the_templates_of_the_site_and_the_locations_they_name()
    {
        var id = Guid.CreateVersion7();
        _db.Add(id, Doors);
        var document = await _type.LoadAsync(id, R.Ct);
        document.ShouldNotBeNull().Content.GetProperty("key").GetString().ShouldBe("site.test");
        List<ConfigDocument> all = [];
        await foreach (var item in _type.ListAsync(new ConfigListQuery(), R.Ct))
        {
            all.Add(item);
        }

        all.ShouldHaveSingleItem().Ref.Id.ShouldBe(id);
        _type.PermissionFor(ConfigAccess.View).Value.ShouldBe("config.reports.view");
        _type.PermissionFor(ConfigAccess.Edit).Value.ShouldBe("config.reports.edit");
        _type.PermissionFor(ConfigAccess.Publish).Value.ShouldBe("config.publish");

        var place = Guid.CreateVersion7();
        var named = R.Template(new GroupBlock("g", R.Data(), "source", [new TableBlock("t", R.Data(arguments: $$$"""{"range":"{{param.range}}","locations":["{{{place}}}"]}"""))]));
        _type.GetReferences(Json(named)).ShouldBe([new ConfigObjectRef("registry.location", place)]);
        var series = R.Template(new TableBlock("t", R.Data("property.series", $$$"""{"range":"{{param.range}}","devices":["{{{place}}}"],"property":"temperature.value","period":"day"}""")));
        var catalogue = new DataSourceCatalogue([new PropertySeriesSource(new FakeSeries(), new Places(), new FakeTypes())]);
        new ReportTemplateObjectType(_store, new TemplateValidator(catalogue), catalogue, _rights).GetReferences(Json(series)).ShouldBe([new ConfigObjectRef("registry.device", place)]);
        _type.GetReferences(R.Json("""{"blocks":[null,{"type":"table","id":"t"}]}""")).ShouldBeEmpty();
    }

    private sealed class Rights : IConfigurationAuthorizer
    {
        public HashSet<Watchpoint.Kernel.Ids.UserId> Operators { get; } = [];

        public ValueTask<bool> IsAllowedAsync(Watchpoint.Kernel.Ids.UserId user, Watchpoint.Kernel.Ids.PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) =>
            ValueTask.FromResult(permission.Value == "reports.operators" && Operators.Contains(user));
    }

    private sealed class Draft(IReadOnlyCollection<DraftEntry> entries, Watchpoint.Kernel.Ids.UserId? actor = null) : IDraftView
    {
        public Watchpoint.Kernel.Ids.UserId? Actor => actor;

        public IReadOnlyCollection<DraftEntry> Entries => entries;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }
}
