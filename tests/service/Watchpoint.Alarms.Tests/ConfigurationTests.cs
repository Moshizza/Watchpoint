using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Scheduling;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>
/// The alarm configuration object types and their applier (spec CFG §4, §7.1; T3.02c). The module adapters' prepare, complete, abort and
/// reload are CFG-U-031, 034 and 036 for the ALM types (CFG §13).
/// </summary>
public sealed class ConfigurationTests : IDisposable
{
    private static readonly RuleTrigger _forced = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());
    private static readonly UserId _alice = UserId.From(Guid.Parse("0a000000-0000-0000-0000-00000000a11c"));
    private readonly Harness _h = new();
    private readonly InMemoryAlarmRuleStore _store = new();
    private readonly InMemoryProcedureStore _procedureStore = new();
    private readonly RuleSet _set = new();
    private readonly AlarmRuleService _rules;
    private readonly ProcedureService _procedures;
    private readonly PriorityBands _bands = new();
    private readonly AlarmConfigApplier _applier;

    public ConfigurationTests()
    {
        _rules = new AlarmRuleService(_store, _h.Compiler, _set, _h.Overrides);
        _procedures = new ProcedureService(_procedureStore);
        _applier = new AlarmConfigApplier(_rules, _procedures, _bands, new StoreAlarmConfigWriter(_store, _procedureStore), _store);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _rules.Dispose();
        _procedures.Dispose();
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task CFG_U_036_Alarm_entries_are_written_in_prepare_and_in_force_after_complete()
    {
        var procedureId = Guid.CreateVersion7();
        _h.Environment.Procedures.Add(ProcedureId.From(procedureId));
        var rule = Harness.Rule(_forced, key: "door.forced") with { Procedure = ProcedureId.From(procedureId) };
        var over = new RuleOverride(Guid.CreateVersion7(), rule.Id, new RuleScope(Devices: [Ids.D1]), null, 50, null, null, null, 0);
        IReadOnlyList<DraftEntry> entries =
        [
            Entry(AlarmDocuments.ProcedureType, procedureId, EntryOperation.Create, Procedure()),
            Entry(AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content),
            Entry(AlarmDocuments.OverrideType, over.Id, EntryOperation.Create, AlarmDocuments.Of(over).Content),
            Entry(AlarmDocuments.SettingsType, AlarmDocuments.SettingsId, EntryOperation.Update, Bands(("urgent", 1, 499), ("normal", 500, 1000))),
        ];
        var context = Context();

        var applied = (await _applier.PrepareApplyAsync(entries, null!, null!, context, Ct)).Value;

        applied.Select(a => a.NewVersion).ShouldBe([1, 1, 1, 1]);
        applied.Take(3).ShouldAllBe(a => a.Before == null && a.After != null);
        _rules.List().ShouldBeEmpty("nothing in memory before the commit");
        _procedures.Current(ProcedureId.From(procedureId)).ShouldBeNull();
        _bands.BandOf(400).ShouldBe("medium");
        (await _store.ListRulesAsync(Ct)).Single().Id.ShouldBe(rule.Id);

        await _applier.CompleteApplyAsync(applied, context, Ct);

        var stored = _rules.Get(rule.Id).Value;
        stored.Version.ShouldBe(1);
        stored.Procedure.ShouldBe(ProcedureId.From(procedureId));
        _set.Index.Rules.Select(r => r.Rule.Id).ShouldBe([rule.Id]);
        _rules.Overrides().Single().Priority.ShouldBe(50);
        _procedures.Current(ProcedureId.From(procedureId))!.Version.ShouldBe(1);
        _bands.BandOf(400).ShouldBe("urgent");
        _bands.Version.ShouldBe(1);
        (await _store.GetSettingAsync(PriorityBands.VersionKey, Ct)).ShouldBe("1");
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task CFG_U_036_Updates_and_deletes_carry_before_and_after_documents()
    {
        var rule = (await _rules.SaveAsync(Harness.Rule(_forced, key: "door.forced", priority: 400), create: true, Ct)).Value;
        var live = AlarmDocuments.Of(rule);
        var edited = AlarmDocuments.Of(rule with { Priority = 100 }).Content;

        var update = await PublishAsync(Entry(AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Update, edited, live.Version));

        update.Single().NewVersion.ShouldBe(2);
        update.Single().Before!.Value.GetProperty("priority").GetInt32().ShouldBe(400);
        update.Single().After!.Value.GetProperty("priority").GetInt32().ShouldBe(100);
        _rules.Get(rule.Id).Value.Priority.ShouldBe(100);
        _set.Index.Rules.Single().Rule.Version.ShouldBe(2);

        var delete = await PublishAsync(Entry(AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Delete, null, 2));

        delete.Single().After.ShouldBeNull();
        _rules.List().ShouldBeEmpty();
        _set.Index.Rules.ShouldBeEmpty();
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task CFG_U_034_A_refused_entry_or_an_abort_releases_the_gates_and_changes_nothing()
    {
        var unknown = Harness.Rule(_forced, key: "door.forced");
        var refused = await _applier.PrepareApplyAsync([Entry(AlarmDocuments.RuleType, unknown.Id.Value, EntryOperation.Update, AlarmDocuments.Of(unknown).Content, 1)],
            null!, null!, Context(), Ct);
        refused.Error.Code.Value.ShouldBe(AlarmErrors.RuleNotFound);
        (await _rules.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct)).IsSuccess.ShouldBeTrue();

        var context = Context();
        var created = Harness.Rule(_forced, key: "b.rule");
        (await _applier.PrepareApplyAsync([Entry(AlarmDocuments.RuleType, created.Id.Value, EntryOperation.Create, AlarmDocuments.Of(created).Content)],
            null!, null!, context, Ct)).IsSuccess.ShouldBeTrue();
        var direct = _rules.SaveAsync(Harness.Rule(_forced, key: "c.rule"), create: true, Ct);
        direct.IsCompleted.ShouldBeFalse("a direct write waits while a publish holds the gate");

        await _applier.AbortApplyAsync(context, Ct);

        (await direct.WaitAsync(TimeSpan.FromSeconds(5), Ct)).IsSuccess.ShouldBeTrue();
        _rules.List().Select(r => r.Key).ShouldBe(["a.rule", "c.rule"]);
        (await _procedures.SaveAsync(new Procedure(default, LocalizedName.Of("p"), [new ProcedureStep("read", ProcedureStepKind.Instruction, LocalizedName.Of("read"), true)], 0),
            create: true, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task CFG_U_036_Reload_reads_the_stored_rules_overrides_procedures_and_bands()
    {
        var rule = Harness.Rule(_forced, key: "door.forced") with { Version = 3 };
        await _store.SaveRuleAsync(rule, Ct);
        await _store.SetSettingAsync(PriorityBands.SettingKey, """[{"name":"all","min":1,"max":1000}]""", Ct);
        await _store.SetSettingAsync(PriorityBands.VersionKey, "7", Ct);

        await _applier.ReloadAsync([new ConfigObjectRef(AlarmDocuments.RuleType, rule.Id.Value)], Ct);

        _rules.Get(rule.Id).Value.Version.ShouldBe(3);
        _set.Index.Rules.Single().Rule.Id.ShouldBe(rule.Id);
        _bands.BandOf(1).ShouldBe("all");
        _bands.Version.ShouldBe(7);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task CFG_U_036_Documents_round_trip_and_name_their_references()
    {
        var procedure = ProcedureId.New();
        var rule = Harness.Rule(_forced, key: "door.forced", scope: new RuleScope(Devices: [Ids.D1], TagsAny: [TagId.New()])) with { Procedure = procedure };
        var document = AlarmDocuments.Of(rule);

        document.Content.TryGetProperty("id", out _).ShouldBeFalse();
        document.Content.TryGetProperty("version", out _).ShouldBeFalse();
        var read = AlarmDocuments.ReadRule(rule.Id.Value, rule.Version, document.Content);
        (read.Id, read.Version, read.Procedure).ShouldBe((rule.Id, rule.Version, rule.Procedure));
        AlarmDocuments.Of(read).Content.GetRawText().ShouldBe(document.Content.GetRawText());
        var references = new AlarmRuleObjectType(_rules, new RuleAutomations(null)).GetReferences(document.Content);
        references.ShouldContain(new ConfigObjectRef(AlarmDocuments.ProcedureType, procedure.Value));
        references.ShouldContain(new ConfigObjectRef("registry.device", Ids.D1.Value));
        references.Count(r => r.Type == "registry.tag").ShouldBe(1);

        var over = new RuleOverride(Guid.CreateVersion7(), rule.Id, new RuleScope(LocationsSubtree: [LocationId.New()]), false, null, null, null, null, 2);
        new AlarmOverrideObjectType(_rules).GetReferences(AlarmDocuments.Of(over).Content).Select(r => r.Type).Order(StringComparer.Ordinal)
            .ShouldBe([AlarmDocuments.RuleType, "registry.location"]);
        await Task.CompletedTask;
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task CFG_U_036_Validation_reports_the_module_checks_as_problems()
    {
        var ruleType = new AlarmRuleObjectType(_rules, new RuleAutomations(null));
        var bad = Harness.Rule(_forced, key: "door.forced", scope: new RuleScope());
        var problems = await ruleType.ValidateAsync(Entry(AlarmDocuments.RuleType, bad.Id.Value, EntryOperation.Create, AlarmDocuments.Of(bad).Content), new EmptyDraft(), Ct);
        problems.Single().Path.ShouldBe("/scope");

        var named = Harness.Rule(_forced, key: "door.forced") with { Procedure = ProcedureId.New() };
        (await ruleType.ValidateAsync(Entry(AlarmDocuments.RuleType, named.Id.Value, EntryOperation.Create, AlarmDocuments.Of(named).Content), new EmptyDraft(), Ct))
            .ShouldBeEmpty("an unknown procedure is a missing reference, checked by CFG against the draft");

        (await ruleType.ValidateAsync(Entry(AlarmDocuments.RuleType, Guid.CreateVersion7(), EntryOperation.Create, Json("""{"key":3}""")), new EmptyDraft(), Ct))
            .Single().Code.ShouldBe(ConfigurationErrors.EntryInvalid);

        var procedures = new AlarmProcedureObjectType(_procedures, new RuleAutomations(null));
        (await procedures.ValidateAsync(Entry(AlarmDocuments.ProcedureType, Guid.CreateVersion7(), EntryOperation.Create, Json("""{"name":{"default":"p"},"steps":[]}""")),
            null!, Ct)).ShouldNotBeEmpty();
        procedures.SupportsSoftLock.ShouldBeTrue();

        var settings = new AlarmSettingsObjectType(_bands);
        (await settings.ValidateAsync(Entry(AlarmDocuments.SettingsType, AlarmDocuments.SettingsId, EntryOperation.Update, Bands(("a", 1, 10))), new EmptyDraft(), Ct))
            .Single().Path.ShouldBe("/priorityBands");
        (await settings.ValidateAsync(Entry(AlarmDocuments.SettingsType, AlarmDocuments.SettingsId, EntryOperation.Delete, null), new EmptyDraft(), Ct))
            .Single().Code.ShouldBe(ConfigurationErrors.PublishNotSupported);
        (await settings.LoadAsync(AlarmDocuments.SettingsId, Ct))!.Version.ShouldBe(0);
        ruleType.PermissionFor(ConfigAccess.Edit).Value.ShouldBe(AlarmPermissions.ConfigEdit);
    }

    private static DraftEntry Entry(string type, Guid id, EntryOperation operation, JsonElement? content, long? baseVersion = null) =>
        new(Guid.CreateVersion7(), new ConfigObjectRef(type, id), operation, baseVersion, content, DateTimeOffset.UnixEpoch);

    private static ConfigApplyContext Context() => new(_alice, ChangeSetId.New(), 1, null);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Procedure() =>
        Json("""{"name":{"default":"Forced door"},"steps":[{"id":"read","kind":"instruction","label":{"default":"Read"},"mandatory":true}]}""");

    private static JsonElement Bands(params (string Name, int Min, int Max)[] bands) =>
        JsonSerializer.SerializeToElement(new { priorityBands = bands.Select(b => new { name = b.Name, min = b.Min, max = b.Max }) });

    private async Task<IReadOnlyList<AppliedEntry>> PublishAsync(params DraftEntry[] entries)
    {
        var context = Context();
        var applied = (await _applier.PrepareApplyAsync(entries, null!, null!, context, Ct)).Value;
        await _applier.CompleteApplyAsync(applied, context, Ct);
        return applied;
    }
}
