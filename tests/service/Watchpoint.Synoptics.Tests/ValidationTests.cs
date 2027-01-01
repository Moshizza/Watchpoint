using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestIds = Watchpoint.Testing.Ids.TestIds;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Shared;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;

namespace Watchpoint.Synoptics.Tests;

public sealed class ValidationTests : IDisposable
{
    private readonly Harness _h = new(new SynopticsSettings { AllowedUrls = ["https://intranet.example/wiki", "http://cam.example:8080"] });

    public void Dispose() => _h.Dispose();

    private static JsonObject Text(string value) => new() { ["en"] = value };

    private static JsonArray Points() => new(new JsonArray(0, 0), new JsonArray(10, 0), new JsonArray(10, 10));

    private static IEnumerable<string> Errors(IEnumerable<Problem> problems) => problems.Where(p => p.Severity == ProblemSeverity.Error).Select(p => p.Code);

    [Fact]
    public async Task SYN_U_001_The_schema_takes_every_element_type_and_refuses_unknown_fields_and_types()
    {
        var file = _h.Files.Add();
        var id = _h.Door.Value.ToString();
        var place = _h.BuildingA.Value.ToString();
        const string Property = "doorPosition.position";
        var instance = Element("smartSymbolInstance", 18, ("definition", TestIds.Uuid(900).ToString()), ("parameters", new JsonObject { ["door"] = id }));
        var plan = Plan(
            _h.DoorElement(1),
            Element("zone", 2, ("points", Points()), ("location", place)),
            Element("cameraCone", 3, ("device", id)),
            Element("link", 4, ("target", new JsonObject { ["location"] = place })),
            Element("commandButton", 5, ("device", id), ("command", "lock.unlock"), ("arguments", new JsonObject { ["seconds"] = 5 })),
            Element("value", 6, ("device", id), ("property", Property)),
            Element("gauge", 7, ("device", id), ("property", Property)),
            Element("bar", 8, ("device", id), ("property", Property)),
            Element("sparkline", 9, ("device", id), ("property", Property)),
            Element("widget", 10, ("widget", "clock")),
            Element("shape", 11, ("shape", "rect")),
            Element("text", 12, ("text", Text("Hall"))),
            Element("image", 13, ("file", file.ToString())),
            Element("icon", 14, ("icon", "door-open")),
            Element("group", 15, ("children", new JsonArray(TestIds.Uuid(1011).ToString(), TestIds.Uuid(1012).ToString()))),
            instance);
        plan["smartSymbols"] = new JsonArray(Definition(TestIds.Uuid(900)));

        Errors(await _h.ProblemsAsync(plan)).ShouldBeEmpty();

        var unknownField = Plan(_h.DoorElement(1, more: ("onload", "alert(1)")));
        var problem = (await _h.ProblemsAsync(unknownField)).ShouldHaveSingleItem();
        problem.Code.ShouldBe(SynopticErrors.DocumentInvalid);
        problem.Path!.ShouldStartWith("/elements/0");

        var unknownType = Plan(Element("script", 1));
        (await _h.ProblemsAsync(unknownType)).ShouldHaveSingleItem().Path.ShouldBe("/elements/0/type");

        var markup = Plan();
        markup["canvas"]!["background"] = new JsonObject { ["svg"] = "<svg/>", ["kind"] = "svg" };
        Errors(await _h.ProblemsAsync(markup)).ShouldAllBe(c => c == SynopticErrors.DocumentInvalid);

        var named = Plan(_h.DoorElement(1));
        named["elements"]![0]!["id"] = "door-of-the-director";
        Errors(await _h.ProblemsAsync(named)).ShouldContain(SynopticErrors.DocumentInvalid, "an id that is not a UUID could carry a name");
    }

    private static JsonObject Definition(Guid id) => new()
    {
        ["id"] = id.ToString(),
        ["name"] = Text("Door"),
        ["parameters"] = new JsonArray(new JsonObject { ["name"] = "door", ["kind"] = "device" }),
        ["elements"] = new JsonArray(new JsonObject { ["type"] = "device", ["device"] = "$door" }),
    };

    [Fact]
    public async Task SYN_U_367_An_image_may_be_a_symbol_of_the_site_and_a_background_may_not()
    {
        var symbol = _h.Files.Add("synoptic.symbol", "image/svg+xml");
        var plan = Plan(Element("image", 1, ("file", symbol.ToString())));
        (await _h.ProblemsAsync(plan)).ShouldBeEmpty();
        // Used as both at once, only the background is wrong.
        var both = (JsonObject)plan.DeepClone();
        both["canvas"]!["background"] = new JsonObject { ["file"] = symbol.ToString(), ["kind"] = "svg" };
        (await _h.ProblemsAsync(both)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            p => p.Code.ShouldBe(SynopticErrors.FileMissing), p => p.Path.ShouldBe("/canvas/background/file"));

        await _h.ApplyAsync(1, Entry(plan));
        _h.Files.References.Where(r => r.Key.Type == "document").SelectMany(r => r.Value).ShouldHaveSingleItem().File.Value.ShouldBe(symbol);
    }

    [Fact]
    public async Task SYN_U_374_The_ground_under_a_background_is_white_or_none()
    {
        var file = _h.Files.Add("synoptic.plan", "image/svg+xml");
        var plan = Plan();
        plan["canvas"]!["background"] = new JsonObject { ["file"] = file.ToString(), ["kind"] = "svg", ["ground"] = "light" };
        Errors(await _h.ProblemsAsync(plan)).ShouldBeEmpty();
        plan["canvas"]!["background"]!["ground"] = "#ff0000";
        var refused = Errors(await _h.ProblemsAsync(plan)).ToList();
        refused.ShouldNotBeEmpty();
        refused.ShouldAllBe(c => c == SynopticErrors.DocumentInvalid);
    }

    [Fact]
    public async Task SYN_U_002_A_missing_target_is_an_error_when_new_and_a_warning_when_published_already()
    {
        var gone = TestIds.Device(99).Value.ToString();
        var plan = Plan(
            Element("device", 1, ("device", gone), ("x", 0), ("y", 0)),
            Element("zone", 2, ("points", Points()), ("location", TestIds.Location(99).Value.ToString())),
            Element("image", 3, ("file", TestIds.Uuid(99).ToString())),
            Element("link", 4, ("target", new JsonObject { ["synoptic"] = TestIds.Uuid(98).ToString() })),
            Element("image", 5, ("file", _h.Files.Add("video.export").ToString())),
            Element("automationButton", 6, ("automation", TestIds.Uuid(97).ToString())));
        string[] codes =
        [
            SynopticErrors.DeviceMissing, SynopticErrors.LocationMissing, SynopticErrors.FileMissing, SynopticErrors.SynopticMissing, SynopticErrors.FileMissing,
            SynopticErrors.AutomationMissing,
        ];

        var fresh = await _h.ProblemsAsync(plan);

        Errors(fresh).ShouldBe(codes, ignoreOrder: true);
        fresh.ShouldContain(p => p.Path == "/elements/0/device");

        _h.Publish(plan);
        var again = await _h.ProblemsAsync((JsonObject)plan.DeepClone(), EntryOperation.Update);

        Errors(again).ShouldBeEmpty();
        again.Where(p => codes.Contains(p.Code)).Count().ShouldBe(codes.Length);
    }

    [Fact]
    public async Task SYN_U_003_Commands_exist_on_the_type_and_their_arguments_fit()
    {
        JsonObject Button(long n, string command, int seconds) => Element("commandButton", n, ("device", _h.Door.Value.ToString()), ("command", command),
            ("arguments", new JsonObject { ["seconds"] = seconds }));
        var group = Element("commandButton", 3, ("group", new JsonObject { ["types"] = new JsonArray("test.window") }), ("command", "lock.unlock"));

        var problems = await _h.ProblemsAsync(Plan(Button(1, "lock.explode", 5), Button(2, "lock.unlock", 999), group));

        problems.Where(p => p.Code == SynopticErrors.CommandInvalid).Select(p => (p.Path, p.Args["reason"])).ShouldBe(
        [
            ("/elements/0/command", "command_unknown"), ("/elements/1/command", "arguments"), ("/elements/2/command", "type_unknown"),
        ], ignoreOrder: true);
        Errors(await _h.ProblemsAsync(Plan(Button(1, "lock.unlock", 5)))).ShouldBeEmpty();
    }

    [Fact]
    public async Task SYN_U_004_Expressions_compile_with_the_engine_on_the_elements_own_device_only()
    {
        JsonObject Rule(string expression) => _h.DoorElement(1, more:
            ("appearance", new JsonArray(new JsonObject { ["when"] = new JsonObject { ["expression"] = expression }, ["badge"] = "x" })));

        Errors(await _h.ProblemsAsync(Plan(Rule("device.doorPosition.position == 'open'")))).ShouldBeEmpty();
        foreach (var bad in new[] { "device.doorPosition.position ==", "device.doorPosition.colour == 'red'", "refs.other.doorPosition.position == 'open'", "1 + 1" })
        {
            var found = await _h.ProblemsAsync(Plan(Rule(bad)));
            found.Count.ShouldBe(1, bad);
            var problem = found[0];
            problem.Code.ShouldBe(SynopticErrors.ExpressionInvalid);
            problem.Path.ShouldBe("/elements/0/appearance/0/when/expression");
        }

        // The schema bounds the length, so that nothing longer reaches the compiler: 500 characters pass, 501 do not.
        static string OfLength(int length) => "device.doorPosition.position != 'open'".PadRight(length);
        Errors(await _h.ProblemsAsync(Plan(Rule(OfLength(500))))).ShouldBeEmpty();
        var refused = await _h.ProblemsAsync(Plan(Rule(OfLength(501))));
        refused.ShouldContain(p => p.Path == "/elements/0/appearance/0/when/expression");
        refused.ShouldAllBe(p => p.Code == SynopticErrors.DocumentInvalid);
        var property = _h.DoorElement(1, more: ("visibleWhen", new JsonObject { ["property"] = "doorPosition.colour", ["equals"] = "red" }));
        (await _h.ProblemsAsync(Plan(property))).ShouldHaveSingleItem().Code.ShouldBe(SynopticErrors.PropertyUnknown);
    }

    [Fact]
    public void SYN_U_197_A_new_plan_is_accepted_only_with_what_a_plan_knows()
    {
        var compiler = new ServiceCollection().AddWatchpointExpressions().BuildServiceProvider().GetRequiredService<IExpressionCompiler>();
        foreach (var v in DeviceVectors.Read(DateTimeOffset.UnixEpoch).Vectors)
        {
            compiler.Compile(v.Source, ExpressionEnvironment.ForSynoptic([v.Type]), ExpectedType.Bool).Success.ShouldBe(v.NewPlan, v.Id);
        }
    }

    [Theory]
    [InlineData("'x' in device.tags", "tags", "expr.member.unavailable")]
    [InlineData("'x' in device.location", "location", "expr.member.unavailable")]
    [InlineData("!device.enabled", "enabled", "expr.member.unavailable")]
    [InlineData("has(device.maintenance)", "maintenance", "expr.member.unavailable")]
    [InlineData("device.attributes.wing == 'north'", "attributes", "expr.member.unavailable")]
    [InlineData("inSchedule('night')", "inSchedule", "expr.member.unavailable")]
    [InlineData("event.kind == 'x'", "event", "expr.member.unavailable")]
    [InlineData("has(device.typo)", "typo", "expr.has.unknown")]
    [InlineData("device.quality('lockable.typo') == 'good'", "lockable.typo", "expr.member.unknown")]
    public async Task SYN_U_198_What_a_plan_does_not_know_is_refused_by_name_and_stays_a_warning_when_published(string expression, string name, string diagnostic)
    {
        var plan = Plan(_h.DoorElement(1, more: ("appearance", new JsonArray(new JsonObject { ["when"] = new JsonObject { ["expression"] = expression }, ["badge"] = "x" }))));

        var refused = (await _h.ProblemsAsync(plan)).ShouldHaveSingleItem();
        refused.Severity.ShouldBe(ProblemSeverity.Error);
        refused.Args["name"].ShouldBe(name);
        refused.Args["diagnostic"].ShouldBe(diagnostic);

        _h.Publish(plan);
        (await _h.ProblemsAsync(plan, EntryOperation.Update)).ShouldHaveSingleItem().Severity.ShouldBe(ProblemSeverity.Warning);
    }

    [Fact]
    public async Task SYN_U_199_The_device_of_an_element_that_shows_none_is_refused()
    {
        var plan = Plan(Element("text", 1, ("text", new JsonObject { ["en"] = "Hall" }), ("x", 10), ("y", 10), ("visibleWhen", new JsonObject { ["expression"] = "device.overall == 'alarm'" })));

        var refused = (await _h.ProblemsAsync(plan)).ShouldHaveSingleItem();
        (refused.Severity, refused.Args["name"], refused.Args["diagnostic"]).ShouldBe((ProblemSeverity.Error, "device", "expr.member.unavailable"));

        _h.Publish(plan);
        (await _h.ProblemsAsync(plan, EntryOperation.Update)).ShouldHaveSingleItem().Severity.ShouldBe(ProblemSeverity.Warning);
    }

    [Fact]
    public async Task SYN_U_187_A_published_expression_whose_attribute_does_not_fit_stays_a_warning()
    {
        JsonObject Rule(string expression) => _h.DoorElement(1, more:
            ("appearance", new JsonArray(new JsonObject { ["when"] = new JsonObject { ["expression"] = expression }, ["badge"] = "x" })));
        const string Before = "device.attributes.wing == 'north'";

        Errors(await _h.ProblemsAsync(Plan(Rule(Before)))).ShouldBe([SynopticErrors.ExpressionInvalid]);

        _h.Publish(Plan(Rule(Before)));
        (await _h.ProblemsAsync(Plan(Rule(Before)), EntryOperation.Update)).ShouldHaveSingleItem().Severity.ShouldBe(ProblemSeverity.Warning);
        const string Other = "device.attributes.wing == 'south'";
        Errors(await _h.ProblemsAsync(Plan(Rule(Other)), EntryOperation.Update)).ShouldBe([SynopticErrors.ExpressionInvalid]);

        // A rollback brings back what was published, also what fitted another type of the attribute.
        foreach (var earlier in new[] { Other, "device.attributes.wing > 3 || device.attributes.wing == true" })
        {
            (await _h.Type().ValidateAsync(Harness.Entry(Plan(Rule(earlier)), EntryOperation.Update), new PublishingTests.RollbackView(), TestContext.Current.CancellationToken))
                .ShouldHaveSingleItem().Severity.ShouldBe(ProblemSeverity.Warning);
        }
    }

    [Theory]
    [InlineData("https://intranet.example/wiki", true)]
    [InlineData("https://intranet.example/wiki/doors?id=1", true)]
    [InlineData("https://intranet.example/wikipedia", false)]
    [InlineData("https://intranet.example/wiki/../admin", false)]
    [InlineData("https://intranet.example.evil.test/wiki", false)]
    [InlineData("http://intranet.example/wiki", false)]
    [InlineData("https://user@intranet.example/wiki", false)]
    [InlineData("https://intranet.example\\@evil.test/wiki", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/relative", false)]
    public async Task SYN_U_005_Only_addresses_on_the_allow_list_are_taken(string url, bool allowed)
    {
        var link = Plan(Element("link", 1, ("target", new JsonObject { ["url"] = url })));
        var page = Plan(Element("widget", 1, ("widget", "webPage"), ("url", url)));

        foreach (var plan in new[] { link, page })
        {
            var errors = Errors(await _h.ProblemsAsync(plan)).ToList();
            errors.ShouldBe(allowed ? [] : [SynopticErrors.UrlNotAllowed]);
        }
    }

    [Fact]
    public async Task SYN_U_184_A_web_page_is_https_only_a_link_need_not_be()
    {
        const string Camera = "http://cam.example:8080/live";

        Errors(await _h.ProblemsAsync(Plan(Element("link", 1, ("target", new JsonObject { ["url"] = Camera }))))).ShouldBeEmpty();
        Errors(await _h.ProblemsAsync(Plan(Element("widget", 1, ("widget", "webPage"), ("url", Camera))))).ShouldBe([SynopticErrors.UrlNotAllowed]);
    }

    [Theory]
    [InlineData("see [here](https://evil.test)")]
    [InlineData("![x](//evil.test/p.png)")]
    [InlineData("<img src=x>")]
    [InlineData("www.evil.test")]
    public async Task SYN_U_005_A_text_widget_holds_no_links_images_or_markup(string markdown)
    {
        var plan = Plan(Element("widget", 1, ("widget", "text"), ("text", Text(markdown))));

        Errors(await _h.ProblemsAsync(plan)).ShouldBe([SynopticErrors.UrlNotAllowed]);
    }

    [Fact]
    public async Task SYN_U_006_Limits_ids_groups_and_layers()
    {
        using var small = new Harness(new SynopticsSettings { MaxElements = 2, MaxDocumentBytes = 2000 });
        (await small.ProblemsAsync(Plan(small.DoorElement(1), small.DoorElement(2), small.DoorElement(3)))).ShouldHaveSingleItem().Args["limit"].ShouldBe("elements");
        (await small.ProblemsAsync(Plan(Element("text", 1, ("text", Text(new string('x', 2000))))))).ShouldHaveSingleItem().Args["limit"].ShouldBe("bytes");

        var twice = await _h.ProblemsAsync(Plan(_h.DoorElement(1), _h.DoorElement(1, x: 500)));
        twice.ShouldContain(p => p.Code == SynopticErrors.DocumentInvalid && (string)p.Args["reason"]! == "id_duplicate");

        JsonObject Group(long n, params long[] children) => Element("group", n, ("children", new JsonArray([.. children.Select(c => (JsonNode)TestIds.Uuid(1000 + c).ToString())])));
        var cycle = await _h.ProblemsAsync(Plan(Group(1, 2), Group(2, 3), Group(3, 1)));
        cycle.ShouldContain(p => (string)p.Args["reason"]! == "group_cycle");
        (await _h.ProblemsAsync(Plan(Group(1, 2, 3), Group(2, 3), Element("shape", 3, ("shape", "rect"))))).ShouldBeEmpty("shared children are no cycle");
        (await _h.ProblemsAsync(Plan(Group(1, 77)))).ShouldContain(p => (string)p.Args["reason"]! == "child_unknown");

        var layer = _h.DoorElement(1);
        layer["layer"] = TestIds.Uuid(201).ToString();
        (await _h.ProblemsAsync(Plan(layer))).ShouldContain(p => (string)p.Args["reason"]! == "layer_unknown");

        var other = Plan();
        other["id"] = TestIds.Uuid(101).ToString();
        (await _h.ProblemsAsync(other)).ShouldContain(p => (string)p.Args["reason"]! == "id_mismatch");
    }

    [Fact]
    public async Task SYN_U_007_Warnings_for_place_overlaps_translations_and_tiny_symbols()
    {
        var plan = Plan(
            _h.DoorElement(1, x: 100),
            _h.DoorElement(2, x: 102),
            _h.DoorElement(3, _h.DoorB, x: 900),
            _h.DoorElement(4, x: 1500, more: ("size", 8)),
            Element("text", 5, ("text", new JsonObject { ["fr"] = "Salle" })));
        plan["location"] = _h.BuildingA.Value.ToString();

        var problems = await _h.ProblemsAsync(plan);

        Errors(problems).ShouldBeEmpty();
        problems.Select(p => (p.Code, p.Path)).ShouldBe(
        [
            (SynopticErrors.SymbolsOverlap, "/elements/1"),
            (SynopticErrors.OutsideLocation, "/elements/2/device"),
            (SynopticErrors.SymbolTooSmall, "/elements/3/size"),
            (SynopticErrors.TranslationMissing, "/elements/4/text"),
        ], ignoreOrder: true);
    }

    [Fact]
    public async Task SYN_U_382_A_plan_may_use_the_location_and_the_devices_its_own_draft_creates()
    {
        var (place, door, lost) = (TestIds.Location(50).Value, TestIds.Device(50).Value, TestIds.Device(51).Value);
        var plan = Plan(
            _h.DoorElement(1, DeviceId.From(door)),
            Element("value", 2, ("device", door.ToString()), ("property", "doorPosition.position")),
            Element("value", 3, ("device", door.ToString()), ("property", "doorPosition.colour")),
            _h.DoorElement(4, DeviceId.From(lost), x: 500));
        plan["location"] = place.ToString();
        var view = new NewDraft(
            New("registry.location", place, """{"name":{"default":"Hall"}}"""),
            New("registry.device", door, $$"""{"type":"{{FakeTypes.Door}}","locationId":"{{place}}"}"""),
            Entry(null, EntryOperation.Delete, lost, "registry.device"));

        (await ErrorsAsync(plan, view)).ShouldBe(
            [(SynopticErrors.DeviceMissing, "/elements/3/device"), (SynopticErrors.PropertyUnknown, "/elements/2/property")], ignoreOrder: true);
    }

    [Fact]
    public async Task SYN_U_384_Whether_a_device_is_outside_of_the_plan_is_asked_of_the_draft()
    {
        var (hall, room) = (TestIds.Location(50).Value, TestIds.Location(51).Value);
        var plan = Plan(_h.DoorElement(1), _h.DoorElement(2, _h.DoorB, x: 500));
        plan["location"] = hall.ToString();
        var place = New("registry.location", hall, """{"name":{"default":"Hall"}}""");
        var below = New("registry.location", room, $$"""{"name":{"default":"Room"},"parentId":"{{hall}}"}""");
        DraftEntry Move(DeviceId device, Guid to) => New("registry.device", device.Value, $$"""{"type":"{{FakeTypes.Door}}","locationId":"{{to}}"}""") with { Operation = EntryOperation.Update };

        (await OutsideAsync(place)).ShouldBe(["/elements/0/device", "/elements/1/device"]);
        (await OutsideAsync(place, below, Move(_h.Door, room), Move(_h.DoorB, hall))).ShouldBeEmpty();

        // Out of the plan's location by the same draft, and two locations that are put into each other.
        plan["location"] = _h.BuildingB.Value.ToString();
        (await OutsideAsync(place, below, Move(_h.Door, _h.BuildingB.Value), Move(_h.DoorB, room))).ShouldBe(["/elements/1/device"]);
        var round = New("registry.location", hall, $$"""{"name":{"default":"Hall"},"parentId":"{{room}}"}""");
        (await OutsideAsync(round, below, Move(_h.Door, _h.BuildingB.Value), Move(_h.DoorB, room))).ShouldBe(["/elements/1/device"]);

        async Task<IEnumerable<string?>> OutsideAsync(params DraftEntry[] entries) =>
            (await _h.Type().ValidateAsync(Entry(plan), new NewDraft(entries), TestContext.Current.CancellationToken)).Where(p => p.Code == SynopticErrors.OutsideLocation).Select(p => p.Path);
    }

    [Fact]
    public async Task SYN_U_383_A_change_of_a_live_device_in_the_draft_tells_an_editor_nothing_about_it()
    {
        _h.Sights.For(Alice).Devices = [_h.Door];
        var plan = Plan(_h.DoorElement(1, _h.DoorB));

        foreach (var operation in new[] { EntryOperation.Create, EntryOperation.Update })
        {
            var entry = New("registry.device", _h.DoorB.Value, $$"""{"type":"{{FakeTypes.Door}}","locationId":"{{_h.BuildingB.Value}}"}""") with { Operation = operation };
            (await ErrorsAsync(plan, new NewDraft(entry) { Editors = [Alice] })).ShouldBe([(SynopticErrors.DeviceMissing, "/elements/0/device")]);
        }
    }

    private async Task<IEnumerable<(string, string?)>> ErrorsAsync(JsonObject plan, IDraftView view) =>
        (await _h.Type().ValidateAsync(Entry(plan), view, TestContext.Current.CancellationToken)).Where(p => p.Severity == ProblemSeverity.Error).Select(p => (p.Code, p.Path));

    private static DraftEntry New(string type, Guid id, string json) => Entry(JsonNode.Parse(json)!.AsObject(), EntryOperation.Create, id, type);
}

[Collection(Timed.Name)]
public sealed class ValidationTimingTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static IEnumerable<string> Errors(IEnumerable<Problem> problems) => problems.Where(p => p.Severity == ProblemSeverity.Error).Select(p => p.Code);

    [Fact]
    public async Task SYN_U_025_The_work_to_validate_a_plan_of_20000_elements_grows_with_their_number()
    {
        const int Count = 20_000;
        var picture = _h.Files.Add().ToString();
        JsonObject Large(int count)
        {
            var plan = Plan([.. Enumerable.Range(0, count).Select(i =>
            {
                var element = i % 10 == 9 ? Element("image", i, ("file", picture), ("x", (i % 200) * 40)) : _h.DoorElement(i, x: (i % 200) * 40);
                element["y"] = (i / 200) * 40;
                return element;
            })]);
            plan["canvas"] = new JsonObject { ["width"] = 8000, ["height"] = 5000 };
            return plan;
        }

        var type = _h.Type();
        var view = new NewDraft();
        var ct = TestContext.Current.CancellationToken;

        // The validation is measured, not the first call of its path (the schema is built there).
        Errors(await type.ValidateAsync(Entry(Large(10)), view, ct)).ShouldBeEmpty();
        var entry = Entry(Large(Count));
        var (devices, files) = (_h.Registry.DeviceReads, _h.Files.InfoReads);

        // The module's validation of the document, which is what SYN §14 bounds; saving the draft around it is CFG's.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var validation = type.ValidateAsync(entry, view, ct);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        validation.IsCompleted.ShouldBeTrue("all of it ran on this thread, so all its memory is counted");
        var problems = await validation;
        (devices, files) = (_h.Registry.DeviceReads - devices, _h.Files.InfoReads - files);

        TestContext.Current.TestOutputHelper!.WriteLine(
            $"SYN-U-025: {allocated / Count} bytes for each element, {devices} device reads, {files} file reads, {elapsed.TotalMilliseconds:F0} ms");
        Errors(problems).ShouldBeEmpty();

        // Memory and reads are the same on every machine, the time is not (TST §4.7). About 16.6 KB for each element, mostly the schema's;
        // work that grows with the square needs far more: one list of the elements for each element is already 160 KB.
        allocated.ShouldBeLessThan(Count * 24_000L, "bytes allocated by the validation");
        files.ShouldBe(1, "2,000 pictures of one file read it once");
        devices.ShouldBeLessThanOrEqualTo(3 * Count, "reads of devices");
        if (Environment.GetEnvironmentVariable(TimingLimits.StrictVariable) == "1")
        {
            elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        }
    }
}

/// <summary>A draft over no published plan: it holds these other entries.</summary>
file sealed class NewDraft(params DraftEntry[] entries) : IDraftView
{
    public IReadOnlyCollection<DraftEntry> Entries => entries;

    public IReadOnlyCollection<UserId> Editors { get; init; } = [];

    public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) =>
        ValueTask.FromResult(new DraftObjectState(DraftObjectSource.Missing, null, null));
}
