using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Kernel.Ids;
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
}
