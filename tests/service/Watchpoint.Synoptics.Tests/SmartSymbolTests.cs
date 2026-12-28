using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Live;
using Watchpoint.Synoptics.Internal.Reading;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Synoptics.Tests;

/// <summary>The smart symbols of the site on plans (spec SYN §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "SYN")]
public sealed class SmartSymbolTests : IDisposable
{
    private const string Type = "synoptics.smartSymbol";

    private static readonly Guid _symbol = TestIds.Uuid(900);
    private static readonly Guid _other = TestIds.Uuid(901);

    private readonly Harness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private static JsonObject Symbol(Guid id, string icon, params string[] slots) => new()
    {
        ["id"] = id.ToString(),
        ["name"] = new JsonObject { ["en"] = "Door block" },
        ["parameters"] = new JsonArray([.. slots.Select(s => new JsonObject { ["name"] = s, ["kind"] = "device" })]),
        ["elements"] = new JsonArray(new JsonObject { ["type"] = "icon", ["icon"] = icon }),
    };

    private JsonObject Instance(long n, Guid symbol, Guid? device = null) =>
        Element("smartSymbolInstance", n, ("definition", symbol.ToString()), ("x", 10), ("y", 10),
            ("parameters", new JsonObject { ["door"] = (device ?? _h.Door.Value).ToString() }));

    private Task<IReadOnlyList<AppliedEntry>> KeepAsync(long version, Guid id, JsonObject symbol, EntryOperation operation = EntryOperation.Create) =>
        _h.ApplyAsync(version, Entry(symbol, operation, id, Type));

    private async Task<JsonObject> ReadAsync(FakeSight? sight = null) =>
        (await _h.Get<SynopticReader>().GetAsync(PlanId, sight ?? new FakeSight(), Ct)).ShouldBeSuccess().Document;

    private static string[] Given(JsonObject plan) =>
        [.. (plan["librarySymbols"] as JsonArray ?? []).Select(d => (string)d!["elements"]![0]!["icon"]!)];

    [Fact]
    public async Task SYN_U_377_A_reader_gets_the_published_symbols_of_the_site_that_what_they_see_uses_and_no_other()
    {
        await KeepAsync(1, _symbol, Symbol(_symbol, "door-open", "door"));
        await KeepAsync(2, _other, Symbol(_other, "flame", "door"));
        await _h.ApplyAsync(3, Entry(Plan(Instance(1, _symbol), Instance(2, _symbol), Instance(3, _other, _h.DoorB.Value))));

        Given(await ReadAsync()).ShouldBe(["door-open", "flame"], ignoreOrder: true);

        // The instance for a device they may not see is left out, and its symbol with it.
        Given(await ReadAsync(new FakeSight { Devices = [_h.Door], Covered = [] })).ShouldBe(["door-open"]);

        // Changed: every plan has it at the next reading. Deleted: the plan says nothing in its place, the viewer does.
        await KeepAsync(4, _symbol, Symbol(_symbol, "lock", "door"), EntryOperation.Update);
        Given(await ReadAsync()).ShouldBe(["lock", "flame"], ignoreOrder: true);
        await _h.ApplyAsync(5, Entry(null, EntryOperation.Delete, _symbol, Type));
        var left = await ReadAsync();
        Given(left).ShouldBe(["flame"]);
        left["elements"]!.AsArray().Count.ShouldBe(3);
    }

    [Fact]
    public async Task SYN_U_377_What_the_plan_itself_holds_goes_before_the_site_and_a_plan_without_symbols_has_none()
    {
        await KeepAsync(1, _symbol, Symbol(_symbol, "door-open", "door"));
        var plan = Plan(Instance(1, _symbol));
        plan["smartSymbols"] = new JsonArray(Symbol(_symbol, "own", "door"));
        await _h.ApplyAsync(2, Entry(plan));

        (await ReadAsync()).ContainsKey("librarySymbols").ShouldBeFalse();
        await _h.ApplyAsync(3, Entry(Plan(_h.DoorElement()), EntryOperation.Update));
        (await ReadAsync()).ContainsKey("librarySymbols").ShouldBeFalse();

        // An answer that was read is no document: what the service added is refused.
        plan = Plan(Instance(1, _symbol));
        plan["librarySymbols"] = new JsonArray(Symbol(_symbol, "own", "door"));
        (await _h.ProblemsAsync(plan)).ShouldContain(p => p.Code == SynopticErrors.DocumentInvalid);
    }

    [Fact]
    public async Task SYN_U_378_A_changed_symbol_is_told_to_who_has_a_plan_open_that_uses_it()
    {
        await KeepAsync(1, _symbol, Symbol(_symbol, "door-open", "door"));
        await KeepAsync(2, _other, Symbol(_other, "flame", "door"));
        await _h.ApplyAsync(3, Entry(Plan(Instance(1, _symbol))));
        async Task<string> StampAsync() => (await ReadAsync()).ToJsonString();
        var before = await StampAsync();
        var told = 0;
        _h.Get<PlanChanges>().Changed += () => told++;

        await KeepAsync(4, _other, Symbol(_other, "snowflake", "door"), EntryOperation.Update);
        (await StampAsync()).ShouldBe(before, "the plan does not use it");
        await KeepAsync(5, _symbol, Symbol(_symbol, "lock", "door"), EntryOperation.Update);

        (await StampAsync()).ShouldNotBe(before);
        told.ShouldBe(2);
    }

    [Fact]
    public async Task SYN_U_379_A_slot_that_is_not_filled_is_a_warning_on_the_plan_and_on_the_symbol()
    {
        await KeepAsync(1, _symbol, Symbol(_symbol, "door-open", "door"));
        (await _h.ProblemsAsync(Plan(Instance(1, _symbol)))).ShouldBeEmpty();
        await _h.ApplyAsync(1, Entry(Plan(Instance(1, _symbol))));

        // Before the new slot is published, the draft of the symbol says how many plans do not fill it.
        var changed = Symbol(_symbol, "door-open", "door", "reader");
        var problem = (await _h.ProblemsAsync(changed, EntryOperation.Update, Type, _symbol)).ShouldHaveSingleItem();
        (problem.Severity, problem.Code, problem.Args["plans"]).ShouldBe((ProblemSeverity.Warning, SynopticErrors.SlotEmptyInPlans, 1));

        await KeepAsync(3, _symbol, changed, EntryOperation.Update);
        problem = (await _h.ProblemsAsync(Plan(Instance(1, _symbol)), EntryOperation.Update)).ShouldHaveSingleItem();
        (problem.Severity, problem.Code, problem.Path, problem.Args["slot"])
            .ShouldBe((ProblemSeverity.Warning, SynopticErrors.SlotEmpty, "/elements/0/parameters", "reader"));

        // A symbol the plan holds itself is looked at in the same way.
        var own = Plan(Instance(1, _other));
        own["smartSymbols"] = new JsonArray(Symbol(_other, "flame", "door", "camera"));
        (await _h.ProblemsAsync(own, EntryOperation.Update)).ShouldHaveSingleItem().Args["slot"].ShouldBe("camera");
    }

    [Fact]
    public async Task SYN_U_380_The_library_says_how_many_plans_use_a_symbol_and_so_does_deleting_it()
    {
        await KeepAsync(1, _symbol, Symbol(_symbol, "door-open", "door"));
        await KeepAsync(2, _other, Symbol(_other, "flame", "door"));
        await _h.ApplyAsync(3, Entry(Plan(Instance(1, _symbol), Instance(2, _symbol))));
        async Task<int[]> PlansAsync(FakeSight sight) =>
            [.. (await _h.Get<SymbolLibrary>().ListAsync("en", Alice, sight, Ct)).Smart.OrderBy(s => s.Id).Select(s => s.Plans)];

        (await PlansAsync(new FakeSight())).ShouldBe([1, 0]);

        // Who has no right over the plans of the whole site is told of those they may open only.
        (await PlansAsync(new FakeSight { Configured = [], Covered = [], Devices = [_h.DoorB] })).ShouldBe([0, 0]);

        var library = _h.Get<SymbolLibrary>();
        // Nor may they change what every plan can use.
        (await library.ListAsync("en", Alice, new FakeSight(), Ct)).ChangesSmart.ShouldBeTrue();
        (await library.ListAsync("en", Alice, new FakeSight { Configured = [] }, Ct)).ChangesSmart.ShouldBeFalse();
        (await library.SmartAsync(_other, new FakeSight(), Ct)).ShouldBeSuccess().Version.ShouldBe(2);
        (await library.SmartAsync(PlanId, new FakeSight(), Ct)).IsSuccess.ShouldBeFalse();
        (await library.SmartAsync(_other, new FakeSight { Looking = false }, Ct)).IsSuccess.ShouldBeFalse();

        async Task<IReadOnlyList<Problem>> DeleteAsync(Guid id, long version)
        {
            var draft = (await _h.Drafts.CreateAsync(LocalizedName.Of("d"), Alice, Ct)).ShouldBeSuccess();
            var entry = new EntryRequest(new ConfigObjectRef(Type, id), EntryOperation.Delete, version, null);
            return (await _h.Drafts.SetEntryAsync(draft.Id, Alice, draft.Version, entry, Ct)).ShouldBeSuccess().Problems;
        }

        var problem = (await DeleteAsync(_symbol, 1)).ShouldHaveSingleItem();
        (problem.Severity, problem.Code, problem.Args["plans"]).ShouldBe((ProblemSeverity.Warning, SynopticErrors.SymbolInUse, 1));
        (await DeleteAsync(_other, 2)).ShouldBeEmpty();
    }
}
