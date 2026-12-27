using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Attributes of devices have the type of the catalogue in automations, and published ones go on when they do not fit (EXP §4.5, AUT §5; T2.08d).</summary>
public sealed class AttributeTypeTests : IDisposable
{
    private const string Before = "device.attributes.heldOpenAfter != 'PT1M' && !inSchedule('office-hours')";

    private readonly Harness _h = new();

    [Fact]
    public void AUT_U_177_A_draft_is_checked_with_the_types_of_the_attributes()
    {
        _h.Compile(With("device.attributes.heldOpenAfter > duration('PT30S')")).Problems.ShouldBeEmpty();
        _h.Compile(With("device.attributes.heldOpenAfter != 'PT1M'")).Problems.Lines().ShouldBe(["aut.expression.invalid /nodes/1/condition"]);
        _h.Compile(With("device.attributes.heldOpen == 'PT1M'")).Problems.Lines().ShouldBe(["aut.expression.invalid /nodes/1/condition"]);
    }

    [Fact]
    public async Task AUT_U_178_A_published_automation_that_compares_as_text_goes_on_and_is_reported()
    {
        var id = Guid.NewGuid();
        foreach (var version in new[] { 1, 2 })
        {
            _h.Store.Versions[(id, version)] = Harness.Element(With(Before)).GetRawText();
        }

        _h.Store.Rows[id] = new AutomationRecord { Id = id, Key = "door-forced", Document = _h.Store.Versions[(id, 2)], Version = 2, PublishedAt = _h.Time.GetUtcNow() };
        await _h.Catalog.LoadAsync(Harness.Ct);

        var live = _h.Catalog.All[AutomationId.From(id)];
        live.Compiled.ShouldNotBeNull();
        var problem = live.Problems.ShouldHaveSingleItem();
        problem.ShouldSatisfyAllConditions(p => p.Code.ShouldBe(AutomationErrors.AttributesUnchecked), p => p.Path.ShouldBe("/nodes/1/condition"), p => p.Severity.ShouldBe(ProblemSeverity.Warning));

        // A run on an earlier version goes on too, and the calendar it names stays protected.
        (await _h.Catalog.FindAsync(AutomationId.From(id), 1, Harness.Ct)).ShouldNotBeNull();
        (await _h.Uses.GetReferencesAsync(Harness.Ct)).ShouldHaveSingleItem().Calendar.ShouldBe("office-hours");
    }

    [Theory]
    [InlineData("device.attributes.heldOpenAfter == true")]
    [InlineData("device.attributes.gone > 3")]
    public async Task AUT_U_179_A_published_automation_goes_on_when_an_attribute_has_another_type_later_or_is_gone(string condition)
    {
        var id = Put(With(condition));
        await _h.Catalog.LoadAsync(Harness.Ct);

        _h.Catalog.All[AutomationId.From(id)].ShouldSatisfyAllConditions(a => a.Compiled.ShouldNotBeNull(),
            a => a.Problems.Lines().ShouldBe(["warning aut.expression.attributes_unchecked /nodes/1/condition"]));
    }

    [Fact]
    public async Task AUT_U_180_A_published_automation_is_refused_only_when_its_expression_changes()
    {
        const string Warned = "warning aut.expression.attributes_unchecked /nodes/1/condition";
        const string Refused = "aut.expression.invalid /nodes/1/condition";
        var id = Put(With(Before));
        async Task<IEnumerable<string>> Check(JsonObject document, Guid? of = null, bool isRollback = false) =>
            (await _h.Documents.ValidateAsync(Harness.Entry(document, EntryOperation.Update, of ?? id), new Harness.View(_h.Alice) { IsRollback = isRollback }, Harness.Ct)).Lines();

        var off = With(Before);
        off["enabled"] = false;
        off["name"]!["default"] = "Another name";
        (await Check(off)).ShouldBe([Warned]);
        (await Check(With("device.attributes.heldOpenAfter != 'PT2M'"))).ShouldBe([Refused]);
        (await Check(With(Before), of: Guid.NewGuid())).ShouldContain(Refused);
        (await Check(With("device.attributes.heldOpenAfter != 'PT2M'"), isRollback: true)).ShouldBe([Warned]);

        // The other problems of a draft stay what they are.
        off["nodes"]![2]!["value"] = "vars.failures";
        (await Check(off)).ShouldBe(["aut.expression.type /nodes/2/value", Warned]);
    }

    [Fact]
    public async Task AUT_U_181_What_an_expression_gives_to_a_variable_or_a_switch_goes_on_too()
    {
        JsonObject Document(string variable) => _h.Document(d =>
        {
            d["nodes"]![2]!["value"] = "device.attributes.heldOpenAfter";
            d["nodes"]![2]!["variable"] = variable;
        });
        var id = Put(Document("note"));
        await _h.Catalog.LoadAsync(Harness.Ct);

        // A duration is no text: the variable took it as one.
        _h.Compile(Document("note")).Problems.Lines().ShouldBe(["aut.expression.type /nodes/2/value"]);
        _h.Catalog.All[AutomationId.From(id)].Problems.Lines().ShouldBe(["warning aut.expression.attributes_unchecked /nodes/2/value"]);
        (await _h.Documents.ValidateAsync(Harness.Entry(Document("note"), EntryOperation.Update, id), new Harness.View(_h.Alice), Harness.Ct)).Lines()
            .ShouldBe(["warning aut.expression.attributes_unchecked /nodes/2/value"]);

        var choice = _h.Document(d => d["nodes"]![1] = JsonNode.Parse(
            """{ "id": "check", "type": "switch", "value": "device.attributes.heldOpenAfter", "cases": [{ "branch": "then", "equals": "PT1M" }] }"""));
        _h.Compile(choice).Problems.Lines().ShouldBe(["aut.expression.type /nodes/1/cases/0/equals"]);
        _h.Store.Rows.Clear();
        (await _h.Documents.ValidateAsync(Harness.Entry(choice, EntryOperation.Update, Put(choice)), new Harness.View(_h.Alice), Harness.Ct)).Lines()
            .ShouldBe(["warning aut.expression.attributes_unchecked /nodes/1/cases/0/equals"]);
    }

    private Guid Put(JsonObject document)
    {
        var id = Guid.NewGuid();
        _h.Store.Rows[id] = new AutomationRecord { Id = id, Key = "door-forced", Document = Harness.Element(document).GetRawText(), Version = 1, PublishedAt = _h.Time.GetUtcNow() };
        return id;
    }

    public void Dispose() => _h.Dispose();

    private JsonObject With(string condition) => _h.Document(d => d["nodes"]![1]!["condition"] = condition);
}
