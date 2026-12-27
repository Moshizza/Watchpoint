using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal;
using Xunit;
using static Watchpoint.Synoptics.Tests.Harness;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Synoptics.Tests;

public sealed class PublishingTests : IDisposable
{
    private const string Document = "synoptics.document";

    private readonly Harness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private JsonObject WithBackground(Guid file)
    {
        var plan = Plan(_h.DoorElement(1));
        plan["canvas"]!["background"] = new JsonObject { ["file"] = file.ToString(), ["kind"] = "image" };
        return plan;
    }

    [Fact]
    public async Task SYN_U_008_Publishing_stores_the_document_and_replaces_its_file_references()
    {
        var first = _h.Files.Add();
        var second = _h.Files.Add();

        var applied = await _h.ApplyAsync(7, Entry(WithBackground(first)));

        _h.Store.Documents[(Document, PlanId)].Version.ShouldBe(7);
        applied.ShouldHaveSingleItem().Before.ShouldBeNull();
        applied[0].NewVersion.ShouldBe(7);
        _h.Files.Of("document", PlanId).ShouldBe([first]);
        _h.Files.Of("publish", TestIds.Uuid(5007)).ShouldBe([first]);

        applied = await _h.ApplyAsync(8, Entry(WithBackground(second), EntryOperation.Update));

        applied[0].Before.ShouldNotBeNull();
        _h.Files.Of("document", PlanId).ShouldBe([second]);
        _h.Files.Of("publish", TestIds.Uuid(5007)).ShouldBe([first], "the version it was published in keeps its file");

        await _h.ApplyAsync(9, Entry(null, EntryOperation.Delete));

        _h.Store.Documents.ShouldBeEmpty();
        _h.Files.Of("document", PlanId).ShouldBeEmpty();
        _h.Files.Of("publish", TestIds.Uuid(5008)).ShouldBe([second]);
    }

    [Fact]
    public async Task SYN_U_018_Smart_symbols_name_slots_and_no_device_of_their_own()
    {
        var id = TestIds.Uuid(900);
        JsonObject Symbol(JsonObject element) => new()
        {
            ["id"] = id.ToString(),
            ["name"] = new JsonObject { ["en"] = "Door" },
            ["parameters"] = new JsonArray(new JsonObject { ["name"] = "door", ["kind"] = "device" }),
            ["elements"] = new JsonArray(element),
        };
        Task<IReadOnlyList<Problem>> Check(JsonObject symbol) => _h.ProblemsAsync(symbol, type: "synoptics.smartSymbol", id: id);

        (await Check(Symbol(new JsonObject { ["type"] = "device", ["device"] = "$door" }))).ShouldBeEmpty();
        (await Check(Symbol(new JsonObject { ["type"] = "device", ["device"] = _h.Door.Value.ToString() }))).ShouldNotBeEmpty();
        (await Check(Symbol(new JsonObject { ["type"] = "device", ["device"] = "$window" }))).ShouldHaveSingleItem().Args["reason"].ShouldBe("slot_unknown");
        (await Check(Symbol(new JsonObject { ["type"] = "text", ["text"] = "$door" }))).ShouldHaveSingleItem().Args["reason"].ShouldBe("slot_unknown");

        var instance = Element("smartSymbolInstance", 1, ("definition", id.ToString()), ("parameters", new JsonObject { ["door"] = _h.Door.Value.ToString() }));
        (await _h.ProblemsAsync(Plan(instance))).ShouldHaveSingleItem().Code.ShouldBe(SynopticErrors.SymbolMissing);
        await _h.ApplyAsync(3, Entry(Symbol(new JsonObject { ["type"] = "device", ["device"] = "$door" }), id: id, type: "synoptics.smartSymbol"));
        (await _h.ProblemsAsync(Plan((JsonObject)instance.DeepClone()))).ShouldBeEmpty();
    }

    [Fact]
    public async Task SYN_U_020_A_rollback_brings_back_the_document_and_its_files_even_when_something_is_gone()
    {
        var file = _h.Files.Add();
        await _h.ApplyAsync(1, Entry(WithBackground(file)));
        var replaced = await _h.ApplyAsync(2, Entry(Plan(), EntryOperation.Update));
        _h.Files.Of("document", PlanId).ShouldBeEmpty();

        // The device is deleted since: the rollback still passes, with a warning.
        _h.Registry.Devices.Remove(_h.Door);
        var old = JsonNode.Parse(replaced[0].Before!.Value.GetRawText())!.AsObject();
        var drafts = _h.Get<IDraftService>();
        var draft = (await drafts.CreateAsync(LocalizedName.Of("undo"), Alice, Ct)).ShouldBeSuccess();
        var view = new RollbackView();
        var problems = await _h.Type().ValidateAsync(Entry(old, EntryOperation.Update), view, Ct);
        problems.ShouldAllBe(p => p.Severity == ProblemSeverity.Warning);
        problems.ShouldContain(p => p.Code == SynopticErrors.DeviceMissing);

        await _h.ApplyAsync(3, Entry((JsonObject)old.DeepClone(), EntryOperation.Update));

        _h.Files.Of("document", PlanId).ShouldBe([file]);
        JsonElement.DeepEquals(SynopticDocuments.Parse(_h.Store.Documents[(Document, PlanId)].Content), Harness.Json(old)).ShouldBeTrue();
    }

    [Fact]
    public async Task SYN_U_023_A_plan_open_in_another_draft_is_locked()
    {
        var locks = _h.Get<ILockService>();
        var reference = new ConfigObjectRef(Document, PlanId);
        (await locks.AcquireAsync(reference, Alice, Ct)).ShouldBeSuccess();
        var draft = (await _h.Drafts.CreateAsync(LocalizedName.Of("b"), Bob, Ct)).ShouldBeSuccess();

        var refused = await _h.Drafts.SetEntryAsync(draft.Id, Bob, draft.Version, new EntryRequest(reference, EntryOperation.Create, null, Harness.Json(Plan())), Ct);

        refused.ShouldFailWith(ConfigurationErrors.LockHeldBy);
    }

    [Fact]
    public void SYN_U_012_The_shared_vectors_migrate_as_expected_and_the_input_stays_as_it_was()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CLAUDE.md")))
        {
            root = Directory.GetParent(root)!.FullName;
        }

        var vectors = Directory.GetFiles(Path.Combine(root, "tests", "vectors", "synoptics"), "*.json", SearchOption.AllDirectories);
        vectors.ShouldNotBeEmpty();
        var migrator = new DocumentMigrator();
        foreach (var path in vectors)
        {
            using var vector = JsonDocument.Parse(File.ReadAllText(path));
            var input = vector.RootElement.GetProperty("input");

            var migrated = migrator.Migrate(input).ShouldBeSuccess();

            JsonElement.DeepEquals(migrated, vector.RootElement.GetProperty("expected")).ShouldBeTrue(path);
            SynopticSchema.ValidateDocument(migrated).ShouldBeEmpty(path);
        }

        // A later version of the product: its steps run in order, on a copy.
        var next = new DocumentMigrator([d => d["kind"] = "diagram", d => d["kind"] = d["kind"] + "2"]);
        var old = Harness.Json(Plan());
        next.Migrate(old).ShouldBeSuccess().GetProperty("kind").GetString().ShouldBe("diagram2");
        old.GetProperty("kind").GetString().ShouldBe("plan");
        old.GetProperty("schemaVersion").GetInt32().ShouldBe(1);
        migrator.Migrate(Harness.Json(new JsonObject { ["schemaVersion"] = 9 })).ShouldFailWith(SynopticErrors.VersionUnsupported);
    }

    [Fact]
    public async Task SYN_U_024_An_old_document_is_migrated_on_read_and_import_logged_once_and_never_rewritten()
    {
        using var h = new Harness(configure: s => s.AddSingleton(new DocumentMigrator([d => d["kind"] = "diagram"])));
        h.Publish(Plan(), 4);
        var stored = h.Store.Documents[(Document, PlanId)].Content;

        var read = await h.Type().LoadAsync(PlanId, Ct);
        await h.Type().LoadAsync(PlanId, Ct);

        read!.Content.GetProperty("schemaVersion").GetInt32().ShouldBe(2);
        read.Content.GetProperty("kind").GetString().ShouldBe("diagram");
        h.Store.Documents[(Document, PlanId)].Content.ShouldBe(stored);
        h.Logs.WithEventId(3370).Count().ShouldBe(1);

        // An imported or drafted old document is checked migrated, and publishing writes it at the current version.
        (await h.ProblemsAsync(Plan(), EntryOperation.Update)).ShouldNotContain(p => p.Severity == ProblemSeverity.Error);
        await h.ApplyAsync(5, Entry(Plan(), EntryOperation.Update));
        SynopticDocuments.Parse(h.Store.Documents[(Document, PlanId)].Content).GetProperty("schemaVersion").GetInt32().ShouldBe(2);
    }

    [Fact]
    public void SYN_U_021_Every_error_and_warning_has_a_text_in_en_fr_ar()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CLAUDE.md")))
        {
            root = Directory.GetParent(root)!.FullName;
        }

        var codes = typeof(SynopticErrors).GetFields().Select(f => (string)f.GetRawConstantValue()!).ToList();
        foreach (var language in new[] { "en", "fr", "ar" })
        {
            var bundle = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "src", "ui", "packages", "i18n", "locales", language, "errors.json")))!;
            codes.Where(c => c.Split('.').Aggregate((JsonNode?)bundle, (node, part) => node?[part]) is not JsonValue).ShouldBeEmpty(language);
        }
    }

    internal sealed class RollbackView : IDraftView
    {
        public bool IsRollback => true;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) =>
            ValueTask.FromResult(new DraftObjectState(DraftObjectSource.Missing, null, null));
    }
}
