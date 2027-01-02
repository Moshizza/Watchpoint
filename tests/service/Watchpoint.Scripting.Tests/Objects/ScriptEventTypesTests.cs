using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Tests.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Objects;

/// <summary>The events that scripts declare (spec SCR §7): what a document may declare, and that no rule loses one without a word.</summary>
public sealed class ScriptEventTypesTests : IDisposable
{
    private readonly FakeScripts _store = new();
    private readonly FakeEventCatalogue _catalogue = new();
    private readonly FakeEventUses _uses = new();
    private readonly FakeUsers _users = new();
    private readonly UserId _publisher = UserId.New();
    private readonly UserId _robot;
    private readonly ScriptEventTypes _types;
    private readonly ScriptDocuments _documents;

    public ScriptEventTypesTests()
    {
        _robot = _users.Add(UserKind.Script);
        var delegation = new FakeDelegation();
        delegation.Trusted.Add(_publisher);
        _types = new ScriptEventTypes(_store, _catalogue);
        _documents = new ScriptDocuments(_store, _users, delegation, new EndpointSecrets(), new FakeTimeProvider(), new FakeLicence(), [_uses]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _types.Dispose();

    [Fact(DisplayName = "SCR_U_132: an event and its fields have plain names, and there are not too many of them")]
    public async Task SCR_U_132_declared()
    {
        var field = new { type = "string" };
        object Type(params string[] fields) => new { title = new { @default = "x" }, severity = "normal", fields = fields.ToDictionary(f => f, _ => field) };

        (await ProblemsAsync(new() { ["roomFull"] = Type("count2", "a") })).ShouldBeEmpty();
        (await ProblemsAsync(new() { ["Room"] = Type(), ["a.b"] = Type(), ["a/b"] = Type(), ["ok"] = Type("x-y"), [new string('a', 64)] = Type() })).ShouldBe(
            ["common.value.invalid_format /eventTypes/Room", "common.value.invalid_format /eventTypes/a.b", "common.value.invalid_format /eventTypes/a~1b",
                "common.value.invalid_format /eventTypes/ok/fields/x-y", "common.value.invalid_format /eventTypes/" + new string('a', 64)], ignoreOrder: true);
        // One name twice: JSON allows it, and only one of them would be known.
        using var twice = JsonDocument.Parse("""
            {"eventTypes":{"full":{"title":{"default":"x"},"severity":"normal","fields":{"a":{"type":"string"},"a":{"type":"number"}}},"full":{"title":{"default":"y"},"severity":"alarm"}}}
            """);
        ScriptEventTypes.Check(twice.RootElement).Select(p => p.Code + " " + p.Path).ShouldBe(["common.value.duplicate /eventTypes/full/fields/a", "common.value.duplicate /eventTypes/full"], ignoreOrder: true);
        (await ProblemsAsync(Enumerable.Range(0, ScriptEventTypes.MaxTypes + 1).ToDictionary(i => "e" + i, _ => Type()))).ShouldHaveSingleItem().ShouldEndWith("/eventTypes");
        (await ProblemsAsync(new() { ["e"] = Type([.. Enumerable.Range(0, ScriptEventTypes.MaxFields + 1).Select(i => "f" + i)]) })).ShouldHaveSingleItem().ShouldEndWith("/eventTypes/e/fields");
    }

    [Fact(DisplayName = "SCR_U_133: the catalogue has the events of the published scripts, also of one that is switched off, and follows a publish")]
    public async Task SCR_U_133_catalogue()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        _store.Put(a, "doors", Document("doors", "full", "empty"));
        _store.Put(b, "lifts", Document("lifts", "stuck") with { enabled = false });
        _store.Put(Guid.NewGuid(), "broken", new { key = "broken", eventTypes = new { full = new { severity = "loud" } } });
        await _types.LoadAsync(Ct);
        _catalogue.Kinds.ShouldBe(["script.doors.empty", "script.doors.full", "script.lifts.stuck"]);

        // Two scripts exchange their keys, without a look at the database.
        await _types.ApplyAsync([Applied(a, Document("lifts", "full")), Applied(b, Document("doors", "stuck"))]);
        _catalogue.Kinds.ShouldBe(["script.doors.stuck", "script.lifts.full"]);
        await _types.ApplyAsync([new AppliedEntry(new ConfigObjectRef(ScriptDocuments.Type, a), EntryOperation.Delete, 3, null, null)]);
        _catalogue.Kinds.ShouldBe(["script.doors.stuck"]);

        // What a rule may name once a draft is published.
        DraftEntry[] draft = [View.Entry(a, Document("gates", "open")), View.Entry(b, Document("doors"), EntryOperation.Update)];
        (_types.Find("script.doors.stuck", []) is not null, _types.Find("script.doors.stuck", draft) is not null, _types.Find("script.gates.open", []) is not null, _types.Find("script.gates.open", draft) is not null).ShouldBe((true, false, false, true));
    }

    [Fact(DisplayName = "SCR_U_134: an event that a rule names goes only with the rule: not by its name, by the key, by another script of that key or with the script")]
    public async Task SCR_U_134_in_use()
    {
        var (a, b, rule) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        _store.Put(a, "doors", Document("doors", "full", "empty"));
        _store.Put(b, "lifts", Document("lifts", "stuck"));
        _uses.Users["script.doors.full"] = new ObjectUse("alarms.rule", rule, "Room is full", "config.alarms.view");
        async Task<IReadOnlyList<Problem>> Said(params DraftEntry[] draft) => [.. (await _documents.ValidateAsync(draft[0], new View(_publisher, draft), Ct)).Where(p => p.Code == "scr.event.in_use")];

        (await Said(View.Entry(a, Document("doors", "full"), EntryOperation.Update))).ShouldBeEmpty();
        var gone = View.Entry(a, Document("doors", "empty"), EntryOperation.Update);
        var problem = (await Said(gone)).ShouldHaveSingleItem();
        (problem.Path, problem.Severity, problem.Args["events"], problem.Args["count"]).ShouldBe(("/eventTypes", ProblemSeverity.Error, "script.doors.full", 1));
        (await Said(View.Entry(a, Document("gates", "full"), EntryOperation.Update))).ShouldHaveSingleItem();
        (await Said(View.Entry(a, Document("lifts", "full"), EntryOperation.Update), View.Entry(b, Document("doors", "full"), EntryOperation.Update))).ShouldHaveSingleItem();
        var delete = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(ScriptDocuments.Type, a), EntryOperation.Delete, 1, null, DateTimeOffset.UnixEpoch);
        (await Said(delete)).ShouldHaveSingleItem().Path.ShouldBeNull();

        var changed = View.Entry(rule, new { }, EntryOperation.Update, "alarms.rule");
        (await Said(gone, changed)).ShouldBeEmpty();
        (await Said(delete, changed)).ShouldBeEmpty();
    }

    private Shape Document(string key, params string[] events) =>
        new(key, true, _robot.Value, "main.js", new() { ["main.js"] = "x" }, events.ToDictionary(e => e, object (_) => new { title = new { @default = "x" }, severity = "warning" }));

    private static AppliedEntry Applied(Guid id, Shape document) =>
        new(new ConfigObjectRef(ScriptDocuments.Type, id), EntryOperation.Update, 2, null, JsonSerializer.SerializeToElement(document));

    private async Task<IReadOnlyList<string>> ProblemsAsync(Dictionary<string, object> events)
    {
        var entry = View.Entry(Guid.NewGuid(), Document("doors") with { eventTypes = events });
        return [.. (await _documents.ValidateAsync(entry, new View(_publisher, entry), Ct)).Select(p => p.Code + " " + p.Path)];
    }

#pragma warning disable IDE1006, SA1300 // The names of the document.
    private sealed record Shape(string key, bool enabled, Guid identity, string entry, Dictionary<string, string> files, Dictionary<string, object> eventTypes);
#pragma warning restore IDE1006, SA1300
}
