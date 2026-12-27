using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Attributes of devices have the type of the catalogue in automations, and published ones from before go on (EXP §4.5, AUT §5; T2.08d).</summary>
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
        problem.ShouldSatisfyAllConditions(p => p.Code.ShouldBe(AutomationErrors.AttributesAsText), p => p.Path.ShouldBe("/nodes/1/condition"), p => p.Severity.ShouldBe(ProblemSeverity.Warning));

        // A run on an earlier version goes on too, and the calendar it names stays protected.
        (await _h.Catalog.FindAsync(AutomationId.From(id), 1, Harness.Ct)).ShouldNotBeNull();
        (await _h.Uses.GetReferencesAsync(Harness.Ct)).ShouldHaveSingleItem().Calendar.ShouldBe("office-hours");
    }

    public void Dispose() => _h.Dispose();

    private JsonObject With(string condition) => _h.Document(d => d["nodes"]![1]!["condition"] = condition);
}
