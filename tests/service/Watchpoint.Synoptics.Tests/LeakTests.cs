using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Synoptics.Internal;
using Watchpoint.Synoptics.Internal.Reading;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Synoptics.Tests;

public sealed class LeakTests : IDisposable
{
    /// <summary>Fields of the schema that hold an id and bind nothing: the element's own, its layer and children, a client's workspace, tags of a selector.</summary>
    private static readonly string[] _notBindings = ["id", "layer", "children", "target/workspace", "group/tags"];

    private readonly Harness _h = new();
    private long _next = 10;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task SYN_U_122_Nothing_a_plan_binds_reaches_a_user_who_sees_one_other_device_on_it()
    {
        var mine = _h.Door.Value.ToString();
        var plan = Plan([_h.DoorElement(1), .. Everything()]);
        plan["location"] = Location();

        // Every element type of the schema, and every field of it that can name something.
        var (types, fields) = SchemaFields();
        var elements = plan["elements"]!.AsArray().Select(e => e!.AsObject()).ToList();
        types.Except(elements.Select(e => (string)e["type"]!)).ShouldBeEmpty("an element type the plan does not have");
        foreach (var (type, field) in fields.Where(f => !_notBindings.Contains(f.Field)))
        {
            var bound = elements.Where(e => (string)e["type"]! == type)
                .SelectMany(e => Bindings.OfElement(Harness.Json(e), string.Empty))
                .Select(b => string.Join('/', b.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => !int.TryParse(s, out _))));
            bound.Any(p => p == field || (field == "parameters/*" && p.StartsWith("parameters/", StringComparison.Ordinal)))
                .ShouldBeTrue($"{type}.{field}: give the test plan one, and Bindings a line");
        }

        // The background and the pictures are the plan itself: whoever may open it sees them, and may read their files (SYN §5.2).
        var pictures = elements.Where(e => (string)e["type"]! == "image" || (string?)e["widget"] == "image").Select(e => (string)e["file"]!).ToHashSet();
        var ids = Bindings.Of(Harness.Json(plan)).Where(b => !b.Path.StartsWith("/canvas/", StringComparison.Ordinal) && b.Id != _h.Door.Value)
            .Select(b => b.Id.ToString()).Where(i => !pictures.Contains(i)).Distinct().ToList();
        ids.Count.ShouldBeGreaterThan(20);
        await _h.ApplyAsync(1, Entry(plan));
        var sight = new FakeSight { Devices = [_h.Door], Locations = [], Covered = [] };

        var (seen, _) = (await _h.Get<SynopticReader>().GetAsync(PlanId, sight, Ct)).ShouldBeSuccess();

        var answer = seen.ToJsonString();
        answer.ShouldContain(mine);
        pictures.ShouldAllBe(p => answer.Contains(p));
        ids.Where(answer.Contains).ShouldBeEmpty();
        seen.ContainsKey("location").ShouldBeFalse("they do not see where the plan is");
    }

    [Fact]
    public async Task SYN_U_121_Only_the_owner_and_those_who_saved_something_count_as_editors()
    {
        _h.Sights.For(Alice).Devices = [_h.Door];
        _h.Sights.For(Bob).Devices = [_h.Door, _h.DoorB];
        var drafts = _h.Drafts;
        var draft = (await drafts.CreateAsync(LocalizedName.Of("d"), Alice, Ct)).ShouldBeSuccess();
        var plan = Harness.Json(Plan(_h.DoorElement(1, _h.DoorB)));
        var reference = new ConfigObjectRef("synoptics.document", PlanId);
        draft = (await drafts.SetEntryAsync(draft.Id, Alice, draft.Version, new EntryRequest(reference, EntryOperation.Create, null, plan), Ct)).ShouldBeSuccess().Draft;
        draft = (await drafts.AddCollaboratorAsync(draft.Id, Alice, draft.Version, Bob, Ct)).ShouldBeSuccess();

        // Invited and nothing more: Bob's sight does not count.
        var invited = (await drafts.ValidateAsync(draft.Id, Alice, Ct)).ShouldBeSuccess();
        invited.Problems.ShouldContain(p => p.Code == Watchpoint.Synoptics.Contracts.SynopticErrors.DeviceMissing);

        var saved = (await drafts.SetEntryAsync(draft.Id, Bob, draft.Version, new EntryRequest(reference, EntryOperation.Create, null, plan), Ct)).ShouldBeSuccess();
        saved.Problems.ShouldBeEmpty();
        saved.Entry!.UpdatedBy.ShouldBe(Bob);
        (await drafts.ValidateAsync(draft.Id, Alice, Ct)).ShouldBeSuccess().Problems.ShouldBeEmpty();
    }

    private string Device() => _h.Registry.AddDevice(_next++, FakeTypes.Door, _h.BuildingB).Value.ToString();

    private string Location() => _h.Registry.AddLocation(_next++).Value.ToString();

    private string File() => _h.Files.Add().ToString();

    private string OtherPlan()
    {
        var id = TestIds.Uuid(_next++);
        var other = Plan(_h.DoorElement(1, _h.DoorB));
        other["id"] = id.ToString();
        _h.Store.Documents[("synoptics.document", id)] = new("synoptics.document", id, 1, other.ToJsonString(), PlanSummary.Of(Harness.Json(other)).Write());
        return id.ToString();
    }

    private IEnumerable<JsonObject> Everything()
    {
        const string Property = "doorPosition.position";
        var n = 100L;
        JsonObject Next(string type, params (string Name, JsonNode? Value)[] fields) => Element(type, n++, fields);
        JsonArray Points() => new(new JsonArray(0, 0), new JsonArray(10, 0), new JsonArray(10, 10));
        yield return Next("device", ("device", Device()), ("x", 1), ("y", 1));
        yield return Next("zone", ("points", Points()), ("location", Location()));
        yield return Next("zone", ("points", Points()), ("devices", new JsonArray(Device(), Device())));
        yield return Next("cameraCone", ("device", Device()));
        yield return Next("link", ("target", new JsonObject { ["location"] = Location() }));
        yield return Next("link", ("target", new JsonObject { ["synoptic"] = OtherPlan() }));
        yield return Next("commandButton", ("device", Device()), ("command", "lock.unlock"));
        yield return Next("commandButton", ("group", new JsonObject { ["location"] = Location(), ["types"] = new JsonArray("test.door") }), ("command", "lock.unlock"));
        yield return Next("automationButton", ("automation", TestIds.Uuid(_next++).ToString()));
        yield return Next("value", ("device", Device()), ("property", Property));
        yield return Next("gauge", ("device", Device()), ("property", Property));
        yield return Next("bar", ("device", Device()), ("property", Property));
        yield return Next("sparkline", ("device", Device()), ("property", Property));
        yield return Next("widget", ("widget", "videoTile"), ("device", Device()));
        yield return Next("widget", ("widget", "stateCounters"), ("location", Location()));
        yield return Next("widget", ("widget", "image"), ("file", File()));
        yield return Next("widget", ("widget", "alarmList"), ("filter", new JsonObject { ["locations"] = new JsonArray(Location()), ["devices"] = new JsonArray(Device()) }));
        yield return Next("widget", ("widget", "chart"), ("series", new JsonArray(new JsonObject { ["device"] = Device(), ["property"] = Property })));
        yield return Next("image", ("file", File()));
        yield return Next("shape", ("shape", "rect"));
        yield return Next("text", ("text", new JsonObject { ["en"] = "Hall" }));
        yield return Next("icon", ("icon", "door-open"));
        yield return Next("group", ("children", new JsonArray(TestIds.Uuid(1100).ToString())));
        yield return Next("smartSymbolInstance", ("definition", TestIds.Uuid(_next++).ToString()), ("parameters", new JsonObject { ["door"] = Device() }));

        // A widget that does not use a file or a device may still name one.
        yield return Next("widget", ("widget", "clock"), ("file", File()), ("device", Device()));
    }

    /// <summary>The element types of the schema, and for each the fields that take an id.</summary>
    private static (List<string> Types, List<(string Type, string Field)> Fields) SchemaFields()
    {
        var root = AppContext.BaseDirectory;
        while (!System.IO.File.Exists(Path.Combine(root, "CLAUDE.md")))
        {
            root = Directory.GetParent(root)!.FullName;
        }

        using var schema = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(root, "schemas", "synoptic.schema.json")));
        List<string> types = [];
        List<(string, string)> fields = [];
        foreach (var definition in schema.RootElement.GetProperty("$defs").EnumerateObject().Where(d => d.Name.StartsWith("element-", StringComparison.Ordinal)))
        {
            var type = definition.Name["element-".Length..];
            types.Add(type);
            fields.AddRange(Ids(definition.Value, string.Empty).Distinct().Select(f => (type, f)));
        }

        return (types, fields);

        static IEnumerable<string> Ids(JsonElement node, string path)
        {
            if (node.TryGetProperty("$ref", out var reference) && reference.GetString() == "#/$defs/id")
            {
                yield return path;
            }

            foreach (var keyword in (string[])["oneOf", "anyOf"])
            {
                if (node.TryGetProperty(keyword, out var options))
                {
                    foreach (var found in options.EnumerateArray().SelectMany(o => Ids(o, path)))
                    {
                        yield return found;
                    }
                }
            }

            if (node.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
            {
                foreach (var found in Ids(items, path))
                {
                    yield return found;
                }
            }

            if (node.TryGetProperty("properties", out var properties))
            {
                foreach (var found in properties.EnumerateObject().SelectMany(p => Ids(p.Value, path.Length == 0 ? p.Name : path + "/" + p.Name)))
                {
                    yield return found;
                }
            }

            if (node.TryGetProperty("additionalProperties", out var more) && more.ValueKind == JsonValueKind.Object)
            {
                foreach (var found in Ids(more, path + "/*"))
                {
                    yield return found;
                }
            }
        }
    }
}

public sealed class IdFormTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    [Theory]
    [InlineData("D")]
    [InlineData("N")]
    [InlineData("B")]
    [InlineData("P")]
    public async Task SYN_U_123_An_id_written_in_any_form_is_a_binding_and_is_judged(string form)
    {
        var theirs = _h.DoorB.Value.ToString(form).ToUpperInvariant();
        var instance = Element("smartSymbolInstance", 2, ("definition", TestIds.Uuid(900).ToString(form)), ("parameters", new JsonObject { ["door"] = theirs }));
        var zone = Element("zone", 3, ("devices", new JsonArray(theirs)));
        var value = Element("value", 4, ("device", theirs), ("property", "doorPosition.position"));
        var plan = Plan(_h.DoorElement(1), instance, zone, value);

        // However it got into the store: the schema asks for the hyphenated form, and reading does not rely on it.
        _h.Publish(plan);
        var summary = PlanSummary.Of(Harness.Json(plan));
        _h.Store.Documents[("synoptics.document", PlanId)] = _h.Store.Documents[("synoptics.document", PlanId)] with { Summary = summary.Write() };

        var (seen, _) = (await _h.Get<SynopticReader>().GetAsync(PlanId, new FakeSight { Devices = [_h.Door], Covered = [] }, TestContext.Current.CancellationToken))
            .ShouldBeSuccess();

        summary.Devices.ShouldBe([_h.Door.Value, _h.DoorB.Value], ignoreOrder: true);
        seen["elements"]!.AsArray().ShouldHaveSingleItem();
        seen.ToJsonString().ShouldNotContain(theirs);
    }
}
