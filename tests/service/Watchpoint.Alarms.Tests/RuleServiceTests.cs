using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Scheduling;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Rule persistence and the rule service (spec ALM §4, §8; ALM-U-128…133).</summary>
[Collection(BusyThreads.Name)]
public sealed class RuleServiceTests : IDisposable
{
    private static readonly RuleTrigger _forced = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());
    private readonly Harness _h = new();
    private readonly InMemoryAlarmRuleStore _store = new();
    private readonly RuleSet _set = new();
    private readonly AlarmRuleService _service;

    public RuleServiceTests() => _service = new AlarmRuleService(_store, _h.Compiler, _set, _h.Overrides);

    public void Dispose() => _service.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_128_Create_replace_and_delete_update_the_index()
    {
        var created = (await _service.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct)).Value;
        created.Version.ShouldBe(1);
        _set.Index.Rules.Select(r => r.Rule.Id).ShouldBe([created.Id]);
        (await _store.ListRulesAsync(Ct)).Single().Id.ShouldBe(created.Id);

        var replaced = (await _service.SaveAsync(created with { Priority = 100 }, create: false, Ct)).Value;
        replaced.Version.ShouldBe(2);
        _set.Index.Rules.Single().Rule.Priority.ShouldBe(100);

        (await _service.DeleteAsync(created.Id, Ct)).IsSuccess.ShouldBeTrue();
        _set.Index.Rules.ShouldBeEmpty();
        (await _service.DeleteAsync(created.Id, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.RuleNotFound);
        (await _service.SaveAsync(created, create: false, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.RuleNotFound);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_142_Rules_and_overrides_are_read_while_they_change()
    {
        var rule = (await _service.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct)).Value;
        using var done = new CancellationTokenSource();
        Task[] readers =
        [
            Read(() => _service.List().Count(r => r.Id == rule.Id).ShouldBe(1)),
            Read(() => _service.Get(rule.Id).IsSuccess.ShouldBeTrue()),
            Read(() => _service.Overrides().ShouldAllBe(o => o.Rule == rule.Id)),
            Read(() =>
            {
                // The engine resolves overrides on the partition workers.
                _h.Overrides.Invalidate();
                _h.Overrides.Resolve(rule, Ids.D1).ShouldNotBeNull();
            }),
        ];

        for (var round = 0; round < 100 && !readers.Any(r => r.IsCompleted); round++)
        {
            var added = new List<Guid>();
            for (var i = 0; i < 10; i++)
            {
                var over = new RuleOverride(Guid.Empty, rule.Id, new RuleScope(Devices: [Ids.D1]), null, 50 + i, null, null, null, 0);
                added.Add((await _service.SaveOverrideAsync(over, create: true, Ct)).Value.Id);
            }

            var other = (await _service.SaveAsync(Harness.Rule(_forced, key: "b.rule"), create: true, Ct)).Value;
            (await _service.DeleteAsync(other.Id, Ct)).IsSuccess.ShouldBeTrue();
            foreach (var id in added)
            {
                (await _service.DeleteOverrideAsync(id, Ct)).IsSuccess.ShouldBeTrue();
            }
        }

        await done.CancelAsync();
        await Task.WhenAll(readers);

        Task Read(Action read) => Task.Factory.StartNew(() =>
        {
            while (!done.IsCancellationRequested)
            {
                read();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_129_Invalid_rules_and_duplicate_keys_are_refused_with_field_errors()
    {
        await _service.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct);

        var duplicate = await _service.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct);
        duplicate.Error.Code.Value.ShouldBe(AlarmErrors.RuleInvalid);
        duplicate.Error.FieldErrors.Select(f => f.Code.Value).ShouldContain(AlarmErrors.RuleKeyDuplicate);

        var empty = Harness.Rule(_forced, key: "b.rule", scope: new RuleScope());
        (await _service.SaveAsync(empty, create: true, Ct)).Error.FieldErrors.Single().Path.ShouldBe("/scope");
        _service.Validate(empty).Valid.ShouldBeFalse();
        _service.Validate(Harness.Rule(_forced, key: "c.rule")).Valid.ShouldBeTrue();
        _service.List().Select(r => r.Key).ShouldBe(["a.rule"]);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_130_Overrides_are_stored_and_used_by_the_engine()
    {
        var rule = (await _service.SaveAsync(Harness.Rule(_forced, key: "a.rule", priority: 400), create: true, Ct)).Value;
        var over = new RuleOverride(Guid.Empty, rule.Id, new RuleScope(Devices: [Ids.D1]), null, 50, null, null, null, 0);

        var saved = (await _service.SaveOverrideAsync(over, create: true, Ct)).Value;
        saved.Version.ShouldBe(1);
        saved.Id.ShouldNotBe(Guid.Empty);
        _h.Overrides.Resolve(rule, Ids.D1).Priority.ShouldBe(50);
        _h.Overrides.Resolve(rule, Ids.D2).Priority.ShouldBe(400);

        (await _service.SaveOverrideAsync(saved with { Priority = 60 }, create: false, Ct)).Value.Version.ShouldBe(2);
        (await _service.SaveOverrideAsync(over with { Rule = AlarmRuleId.New() }, create: true, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.RuleNotFound);
        (await _service.SaveOverrideAsync(saved with { Id = Guid.NewGuid() }, create: false, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.OverrideNotFound);

        (await _service.DeleteOverrideAsync(saved.Id, Ct)).IsSuccess.ShouldBeTrue();
        _h.Overrides.Resolve(rule, Ids.D1).Priority.ShouldBe(400);
        (await _service.DeleteOverrideAsync(saved.Id, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.OverrideNotFound);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_131_Stored_rules_load_and_a_rule_that_does_not_compile_stays_stored_but_does_not_run()
    {
        var good = Harness.Rule(_forced, key: "good.rule");
        var bad = Harness.Rule(_forced, key: "bad.rule", scope: new RuleScope());
        await _store.SaveRuleAsync(good, Ct);
        await _store.SaveRuleAsync(bad, Ct);

        var failed = await _service.LoadAsync(Ct);

        failed.Single().Rule.ShouldBe(bad.Id);
        failed.Single().Problems.Select(p => p.Code).ShouldContain(AlarmErrors.RuleScopeEmpty);
        _set.Index.Rules.Select(r => r.Rule.Id).ShouldBe([good.Id]);
        _service.List().Count.ShouldBe(2);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_132_Template_installer_creates_one_rule_per_wanted_template_and_never_changes_existing_ones()
    {
        var template = Harness.Rule(_forced, key: "std.ac.door.forced");
        var system = Harness.Rule(new RuleTrigger.OnEvent(["sysevent:identity.accountLocked"], null, new EndMode.Immediate()), key: "std.system.accountLocked", scope: new RuleScope(System: true));
        var unrelated = Harness.Rule(_forced, key: "std.other");
        var installer = new TemplateInstaller(new Demand("std.ac.door.forced", "std.missing"), [new Templates(template, system, unrelated)], _service, new TemplateStates(_store), Microsoft.Extensions.Logging.Abstractions.NullLogger<TemplateInstaller>.Instance);

        var first = await installer.InstallAsync(Ct);
        first.ShouldBe(["std.ac.door.forced", "std.system.accountLocked"]);
        _service.List().Single(r => r.Key == "std.ac.door.forced").TemplateKey.ShouldBe("std.ac.door.forced");

        var edited = _service.List().Single(r => r.Key == "std.ac.door.forced") with { Priority = 77 };
        await _service.SaveAsync(edited, create: false, Ct);
        (await installer.InstallAsync(Ct)).ShouldBeEmpty();
        _service.List().Count.ShouldBe(2);
        _service.List().Single(r => r.Key == "std.ac.door.forced").Priority.ShouldBe(77);
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_133_Priority_bands_persist_and_restore()
    {
        var bands = new PriorityBands();
        bands.TryReplace([new PriorityBand("urgent", 1, 500), new PriorityBand("routine", 501, 1000)]).ShouldBeTrue();
        var json = bands.ToJson();

        var restored = new PriorityBands();
        restored.TryLoad(json).ShouldBeTrue();
        restored.BandOf(501).ShouldBe("routine");
        restored.TryLoad("not json").ShouldBeFalse();
        restored.TryLoad("[]").ShouldBeFalse();
        restored.Bands.Count.ShouldBe(2);
    }

    private sealed class Demand(params string[] keys) : IDefaultRuleDemand
    {
        public IReadOnlyList<string> TemplateKeys() => keys;
    }

    private sealed class Templates(params AlarmRule[] rules) : IAlarmRuleTemplateSource
    {
        IReadOnlyList<AlarmRule> IAlarmRuleTemplateSource.Templates => rules;
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_160_A_rule_reports_every_calendar_it_names_and_holds_them_while_it_is_saved()
    {
        var usage = new FakeCalendarUsage("office-hours", "night", "weekend");
        _h.Environment.CalendarKeys.Add("weekend");
        using var service = new AlarmRuleService(_store, _h.Compiler, _set, _h.Overrides, calendarUsage: usage);
        var references = new RuleCalendars(service);
        var rule = Harness.Rule(_forced, key: "a.rule") with
        {
            ActiveCalendar = "night",
            PriorityByCalendar = [new CalendarPriority("office-hours", 100)],
            Condition = "inSchedule(\"weekend\") || inSchedule(\"night\")",
        };

        var saved = (await service.SaveAsync(rule, create: true, Ct)).Value;

        usage.Begun.ShouldBe(["office-hours", "night", "weekend"]);
        usage.Open.ShouldBe(0);
        var live = await references.GetReferencesAsync(Ct);
        live.Select(r => r.Calendar).ShouldBe(["office-hours", "night", "weekend"]);
        live.ShouldAllBe(r => r.Kind == "alarms.rule" && r.Id == saved.Id.Value && r.Name == saved.Name.Default && r.Permission == "config.alarms.view");

        // The same in a draft; other types and unreadable documents have none.
        var entry = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef("alarms.rule", saved.Id.Value), EntryOperation.Update, 1, AlarmDocuments.Of(rule with { ActiveCalendar = null, Condition = null }).Content, default);
        references.ReferencesIn(entry).Select(r => r.Calendar).ShouldBe(["office-hours"]);
        references.ReferencesIn(entry with { Ref = new ConfigObjectRef("alarms.procedure", saved.Id.Value) }).ShouldBeEmpty();
        references.ReferencesIn(entry with { Content = System.Text.Json.JsonDocument.Parse("""{"trigger":7}""").RootElement }).ShouldBeEmpty();

        // The calendar is being deleted at that moment: the rule is refused and nothing is stored.
        usage.Calendars.Remove("night");
        var refused = await service.SaveAsync(rule with { Key = "b.rule" }, create: true, Ct);
        refused.Error.Code.Value.ShouldBe(AlarmErrors.RuleCalendarUnknown);
        refused.Error.Kind.ShouldBe(ErrorKind.Conflict);
        (await _store.ListRulesAsync(Ct)).Count.ShouldBe(1);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_295_A_rule_may_name_an_event_that_a_script_declares_in_the_same_draft_and_runs_as_soon_as_it_exists()
    {
        const string Full = "script.doors.full";
        var scripts = new FakeScriptEvents();
        using var service = new AlarmRuleService(_store, _h.Compiler, _set, _h.Overrides, draftEvents: scripts);
        var rule = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["sysevent:" + Full])), key: "a.rule");

        // Nobody declares it yet. In a draft what counts is what the scripts declare afterwards.
        service.Validate(rule).Problems.Select(p => p.Code).ShouldBe([AlarmErrors.RuleEventKindUnknown]);
        service.Validate(rule, draft: []).Valid.ShouldBeFalse();
        scripts.Then.Add(Full);
        service.Validate(rule, draft: []).Valid.ShouldBeTrue();
        scripts.Then.Clear();
        _h.Environment.SystemKinds.Add("sysevent:" + Full);
        service.Validate(rule, draft: []).Valid.ShouldBeFalse("the draft takes it away");

        // Published before the event was there, and compiled again when it is.
        _h.Environment.SystemKinds.Remove("sysevent:" + Full);
        var stored = rule with { Id = AlarmRuleId.New(), Version = 1 };
        await _store.SaveRuleAsync(stored, Ct);
        await service.LoadAsync(Ct);
        _set.Index.Rules.ShouldBeEmpty();
        _h.Environment.SystemKinds.Add("sysevent:" + Full);
        var events = new FakeScriptCatalogue();
        var trigger = new RuleEventKindTrigger(service, events, Microsoft.Extensions.Logging.Abstractions.NullLogger<RuleEventKindTrigger>.Instance);
        await trigger.StartAsync(Ct);
        events.Replace([]);
        await Eventually.UntilAsync(() => _set.Index.Rules.Count == 1, ct: Ct);
        await trigger.StopAsync(Ct);

        // Who uses it, unless the draft has the rule too.
        var uses = new RuleEventKinds(service);
        var use = uses.UsersOf(new HashSet<string> { Full, "script.doors.other" }, []).ShouldHaveSingleItem();
        (use.Kind, use.Id, use.Name, use.Permission).ShouldBe(("alarms.rule", stored.Id.Value, rule.Name.Default, "config.alarms.view"));
        uses.UsersOf(new HashSet<string> { "script.doors.other" }, []).ShouldBeEmpty();
        uses.UsersOf(new HashSet<string> { Full }, [new DraftEntry(Guid.NewGuid(), new ConfigObjectRef("alarms.rule", stored.Id.Value), EntryOperation.Delete, 1, null, default)]).ShouldBeEmpty();
    }

    private sealed class FakeScriptEvents : IDraftEventKinds
    {
        public HashSet<string> Then { get; } = [];

        public System.Text.Json.JsonElement? Find(string kind, IReadOnlyCollection<DraftEntry> draft) => Then.Contains(kind) ? default(System.Text.Json.JsonElement) : null;
    }

    private sealed class FakeScriptCatalogue : Watchpoint.Events.Contracts.IScriptEventCatalogue
    {
        public event EventHandler? Changed;

        public void Replace(IReadOnlyList<Watchpoint.Events.Contracts.SystemEventDefinition> definitions) => Changed?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_225_The_notify_actions_are_those_in_force_or_as_a_draft_leaves_them()
    {
        static AlarmRule Notifying(string key, string to) => Harness.Rule(_forced, key: key) with
        {
            Actions =
            [
                new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Notify, JsonDocument.Parse($$"""{"to":"{{to}}"}""").RootElement.Clone()),
                new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Popup, JsonDocument.Parse("{}").RootElement.Clone()),
            ],
        };
        var first = (await _service.SaveAsync(Notifying("a.rule", "a"), create: true, Ct)).Value;
        var second = (await _service.SaveAsync(Notifying("b.rule", "b") with { Enabled = false }, create: true, Ct)).Value;
        var actions = new RuleNotifyActions(_service);
        string[] To(params DraftEntry[] draft) => [.. actions.List(draft).Select(a => a.Parameters.GetProperty("to").GetString()!).Order(StringComparer.Ordinal)];
        DraftEntry Entry(Guid id, EntryOperation operation, AlarmRule? rule) =>
            new(Guid.NewGuid(), new ConfigObjectRef("alarms.rule", id), operation, null, rule is null ? null : AlarmDocuments.Of(rule).Content, DateTimeOffset.UnixEpoch);

        To().ShouldBe(["a", "b"], "a rule that is switched off may be switched on again");
        actions.List([])[0].Name.ShouldBe(first.Name.Default);
        To(Entry(first.Id.Value, EntryOperation.Delete, null)).ShouldBe(["b"]);
        To(Entry(second.Id.Value, EntryOperation.Update, Notifying("b.rule", "c")), Entry(Guid.NewGuid(), EntryOperation.Create, Notifying("d.rule", "d"))).ShouldBe(["a", "c", "d"]);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_161_A_calendar_that_does_not_exist_is_refused_in_a_condition_too()
    {
        var refused = await _service.SaveAsync(Harness.Rule(_forced, key: "a.rule") with { Condition = "inSchedule(\"gone\")" }, create: true, Ct);

        var error = refused.Error.FieldErrors.ShouldHaveSingleItem();
        (error.Path, error.Code.Value, error.Args["calendar"]).ShouldBe(("/condition", AlarmErrors.RuleCalendarUnknown, (object?)"gone"));
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_162_A_stored_rule_whose_calendar_is_missing_is_reported_and_runs_again_when_the_calendar_is_back()
    {
        await _store.SaveRuleAsync(Harness.Rule(_forced, key: "gated.rule") with { Version = 1, ActiveCalendar = "gone" }, Ct);
        await _store.SaveRuleAsync(Harness.Rule(_forced, key: "condition.rule") with { Version = 1, Condition = "!inSchedule(\"gone\")" }, Ct);

        var failed = await _service.LoadAsync(Ct);

        // The gated rule does not run; the other one still does (inSchedule is false), and both are reported.
        failed.ShouldHaveSingleItem().Problems.Single().Code.ShouldBe(AlarmErrors.RuleCalendarUnknown);
        _set.Index.Rules.Select(r => r.Rule.Key).ShouldBe(["condition.rule"]);
        (await new RuleCalendars(_service).GetReferencesAsync(Ct)).Select(r => r.Calendar).ShouldBe(["gone", "gone"]);

        var trigger = new RuleCalendarTrigger(_service, _h.Calendars, NullLogger<RuleCalendarTrigger>.Instance);
        await trigger.StartAsync(Ct);
        _h.Environment.CalendarKeys.Add("gone");
        _h.Calendars.RaiseChanged();
        await Eventually.UntilAsync(() => _set.Index.Rules.Count == 2, ct: Ct);
        await trigger.StopAsync(Ct);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_207_Rules_read_again_without_a_change_keep_their_delays_counts_and_sequences()
    {
        var minute = TimeSpan.FromMinutes(1);
        var held = Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "a.held", start: minute, end: minute);
        var delayed = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()), key: "b.delayed", start: minute);
        var counted = Harness.Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 3, minute, PerDevice: true, new EndMode.Immediate()), key: "c.counted");
        var sequence = Harness.Rule(new RuleTrigger.OnSequence([new SequenceStep(["accessEvents.granted"], null, false), new SequenceStep(["doorPosition.opened"], null, false)], minute,
            SameDevice: true, new EndMode.Immediate()), key: "d.sequence");
        foreach (var rule in new[] { held, delayed, counted, sequence })
        {
            await _store.SaveRuleAsync(rule with { Version = 1 }, Ct);
        }

        (await _service.LoadAsync(Ct)).ShouldBeEmpty();
        var evaluator = Evaluator();

        // Each step is followed by what a write to the alarm settings on another node brings: everything read again, and a tick.
        async Task<List<AlarmRequest>> StepAsync(int seconds, params AlarmInput[] inputs)
        {
            var requests = inputs.SelectMany(evaluator.Process).ToList();
            (await _service.LoadAsync(Ct)).ShouldBeEmpty();
            requests.AddRange(evaluator.Process(Harness.Tick(seconds)));
            return requests;
        }

        _h.Devices.Position(Ids.D1, "heldOpen");
        (await StepAsync(0, Harness.State(Ids.D1), Harness.Event("doorPosition.forced", Ids.D2), Harness.Event("accessEvents.denied", Ids.D3),
            Harness.Event("accessEvents.granted", Ids.D3))).ShouldBeEmpty();
        (await StepAsync(20, Harness.Event("accessEvents.denied", Ids.D3, 20))).ShouldBeEmpty();
        Raised(await StepAsync(40, Harness.Event("accessEvents.denied", Ids.D3, 40), Harness.Event("doorPosition.opened", Ids.D3, 40))).ShouldBe([counted.Id, sequence.Id]);
        (await StepAsync(59)).ShouldBeEmpty();
        Raised(await StepAsync(60)).ShouldBe([held.Id, delayed.Id], ignoreOrder: true);
        (await StepAsync(65)).ShouldBeEmpty("raised once");

        _h.Devices.Position(Ids.D1, "closed");
        (await StepAsync(70, Harness.State(Ids.D1, 70))).ShouldBeEmpty();
        (await StepAsync(129)).ShouldBeEmpty();
        (await StepAsync(130)).ShouldHaveSingleItem().ShouldBeOfType<AlarmRequest.Resolve>().Rule.ShouldBe(held.Id);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_208_A_changed_rule_read_before_what_it_names_goes_on_as_it_was()
    {
        var held = Harness.Rule(new RuleTrigger.OnState("device.doorPosition.position == \"heldOpen\""), key: "a.held", start: TimeSpan.FromMinutes(1)) with { Version = 1 };
        await _store.SaveRuleAsync(held, Ct);
        await _service.LoadAsync(Ct);
        var evaluator = Evaluator();
        _h.Devices.Position(Ids.D1, "heldOpen");
        evaluator.Process(Harness.State(Ids.D1)).ShouldBeEmpty();

        // Another node published the rule with a new calendar and a new procedure; this one knows neither yet.
        var procedure = ProcedureId.New();
        await _store.SaveRuleAsync(held with { Version = 2, Priority = 100, ActiveCalendar = "new", Procedure = procedure }, Ct);
        (await _service.LoadAsync(Ct)).ShouldHaveSingleItem().Problems.Select(p => p.Code)
            .ShouldBe([AlarmErrors.RuleCalendarUnknown, AlarmErrors.RuleProcedureUnknown], ignoreOrder: true);
        _service.GoesOnAsBefore(held.Id).ShouldBeTrue();
        _service.Faults().ShouldHaveSingleItem().Rule.ShouldBe(held.Id);
        _set.Index.Rules.ShouldHaveSingleItem().Rule.Version.ShouldBe(1);
        evaluator.Process(Harness.Tick(30)).ShouldBeEmpty();

        _h.Environment.Procedures.Add(procedure);
        _h.Environment.CalendarKeys.Add("new");
        _h.Calendars.Active.Add("new");
        await _service.CalendarsChangedAsync(Ct);
        _service.GoesOnAsBefore(held.Id).ShouldBeFalse();
        _service.Faults().ShouldBeEmpty();
        evaluator.Process(Harness.Tick(60)).ShouldHaveSingleItem().ShouldBeOfType<AlarmRequest.Raise>().Priority.ShouldBe(100, "at its time, as it is now");

        // Switched off: it does not go on, whatever is missing.
        await _store.SaveRuleAsync(held with { Version = 3, Enabled = false, ActiveCalendar = "newer" }, Ct);
        await _service.LoadAsync(Ct);
        _set.Index.Rules.ShouldBeEmpty();
        _set.IsDeleted(held.Id).ShouldBeFalse();
    }

    private static List<AlarmRuleId> Raised(IEnumerable<AlarmRequest> requests) => [.. requests.OfType<AlarmRequest.Raise>().Select(r => r.Rule)];

    /// <summary>An evaluator over the rules in force, as the host builds it.</summary>
    private RuleEvaluator Evaluator() => new(() => _set.Index, _h.Scope, _h.Overrides, _h.Facts, _h.Devices, _h.Calendars, () => _h.Zone);
}
