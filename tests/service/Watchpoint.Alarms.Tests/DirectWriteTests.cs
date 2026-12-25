using System.Data.Common;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Procedures;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Direct writes of the alarm configuration, without a publish (spec ALM §8, STO §7.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class DirectWriteTests : IDisposable
{
    private static readonly RuleTrigger _forced = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());
    private readonly Harness _h = new();
    private readonly InMemoryAlarmRuleStore _store = new();
    private readonly InMemoryProcedureStore _procedureStore = new();
    private readonly TemplateStates _states;
    private readonly RuleSet _set = new();
    private readonly PriorityBands _bands = new();
    private readonly BrokenWriter _database;
    private readonly AlarmRuleService _rules;
    private readonly ProcedureService _procedures;
    private readonly AlarmSettings _settings;

    public DirectWriteTests()
    {
        _database = new BrokenWriter(new StoreAlarmConfigWriter(_store, _procedureStore));
        var writes = new AlarmWrites(_database);
        _states = new TemplateStates(_store);
        _rules = new AlarmRuleService(_store, _h.Compiler, _set, _h.Overrides, _states, writes: writes);
        _procedures = new ProcedureService(_procedureStore, writes);
        _settings = new AlarmSettings(_bands, _rules, writes);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _rules.Dispose();
        _procedures.Dispose();
        _states.Dispose();
    }

    [Fact]
    public async Task ALM_U_226_Nothing_is_in_force_that_the_database_did_not_take()
    {
        var rule = (await _rules.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct)).Value;
        var change = (await _rules.SaveOverrideAsync(new RuleOverride(Guid.Empty, rule.Id, new RuleScope(Devices: [Ids.D1]), null, 7, null, null, null, 0), create: true, Ct)).Value;
        var procedure = (await _procedures.SaveAsync(Steps("Call"), create: true, Ct)).Value;
        _database.Down = true;

        await Should.ThrowAsync<InvalidOperationException>(() => _rules.DeleteAsync(rule.Id, Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => _rules.SaveAsync(rule with { Priority = 1 }, create: false, Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => _rules.DeleteOverrideAsync(change.Id, Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => _procedures.DeleteAsync(procedure.Id, _ => [], Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => _settings.SaveBandsAsync([new PriorityBand("all", 1, 1000)], 0, Ct));

        _rules.Get(rule.Id).Value.ShouldBe(rule);
        _set.Index.Rules.Single().Rule.ShouldBe(rule);
        _rules.Overrides().ShouldBe([change]);
        _procedures.Current(procedure.Id).ShouldNotBeNull();
        (_bands.Bands, _bands.Version).ShouldBe((PriorityBands.Default, 0));

        _database.Down = false;
        (await _rules.DeleteAsync(rule.Id, Ct)).IsSuccess.ShouldBeTrue("no gate stays held");
        (await _procedures.DeleteAsync(procedure.Id, _rules.UsingProcedure, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_227_A_change_made_on_an_older_version_is_refused_with_both_versions()
    {
        var rule = (await _rules.SaveAsync(Harness.Rule(_forced, key: "a.rule"), create: true, Ct)).Value;
        var procedure = (await _procedures.SaveAsync(Steps("Call"), create: true, Ct)).Value;
        (await _rules.SaveAsync(rule with { Priority = 100 }, create: false, 1, Ct)).Value.Version.ShouldBe(2);
        (await _procedures.SaveAsync(procedure with { Name = LocalizedName.Of("Look") }, create: false, 1, Ct)).Value.Version.ShouldBe(2);
        (await _settings.SaveBandsAsync([new PriorityBand("all", 1, 1000)], 0, Ct)).Value.Version.ShouldBe(1);

        Refused((await _rules.SaveAsync(rule with { Priority = 200 }, create: false, 1, Ct)).Error, "1", "2");
        Refused((await _procedures.SaveAsync(procedure, create: false, 1, Ct)).Error, "1", "2");
        Refused((await _settings.SaveBandsAsync(PriorityBands.Default, 0, Ct)).Error, "0", "1");

        _rules.Get(rule.Id).Value.Priority.ShouldBe(100);
        _bands.Bands.Single().Name.ShouldBe("all");
        (await _settings.SaveBandsAsync([new PriorityBand("half", 1, 500)], 1, Ct)).Error.Kind.ShouldBe(ErrorKind.Validation);

        static void Refused(Error error, string expected, string actual)
        {
            error.Code.ShouldBe(CommonErrorCodes.VersionConflict);
            (error.Args["expected"], error.Args["actual"]).ShouldBe((expected, actual));
        }
    }

    [Fact]
    public async Task ALM_U_228_A_template_is_installed_as_the_site_knows_it_in_the_write_itself()
    {
        var door = Harness.Rule(_forced, key: "std.door");
        var gate = Harness.Rule(_forced, key: "std.gate");

        // The rule and what is remembered of its template are one write.
        _database.Down = true;
        await Should.ThrowAsync<InvalidOperationException>(() => _rules.InstallAsync(door, Ct));
        (await _states.GetAsync(Ct)).ShouldBeEmpty();
        _database.Down = false;
        (await _rules.InstallAsync(door, Ct)).Value.ShouldBeTrue();
        (await _rules.InstallAsync(door, Ct)).Value.ShouldBeFalse("there is one");
        (await _states.GetAsync(Ct))["std.door"].ShouldBe(new TemplateState(TemplateStates.Hash(door), false));

        // Another node dismissed one template: what this node writes about another keeps that.
        await _store.SetSettingAsync(TemplateStates.SettingKey, TemplateStates.Merge(await _store.GetSettingAsync(TemplateStates.SettingKey, Ct),
            new Dictionary<string, TemplateState> { ["std.gate"] = new(null, Dismissed: true) }), Ct);
        (await _rules.DeleteAsync(_rules.List().Single().Id, Ct)).IsSuccess.ShouldBeTrue();

        (await _states.GetAsync(Ct)).ShouldBe(new Dictionary<string, TemplateState>
        {
            ["std.door"] = new(TemplateStates.Hash(door), true),
            ["std.gate"] = new(null, true),
        }, ignoreOrder: true);
        (await _rules.InstallAsync(gate, Ct)).Value.ShouldBeFalse();
        (await _rules.InstallAsync(door, Ct)).Value.ShouldBeFalse();
        _rules.List().ShouldBeEmpty();
    }

    private static Procedure Steps(string name) =>
        new(default, LocalizedName.Of(name), [new ProcedureStep("call", ProcedureStepKind.Instruction, LocalizedName.Of("Call"), false, null)], 0);

    /// <summary>A database that can fail.</summary>
    private sealed class BrokenWriter(IAlarmConfigWriter inner) : IAlarmConfigWriter
    {
        public bool Down { get; set; }

        public Task WriteAsync(AlarmConfigWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct) =>
            Down ? Task.FromException(new InvalidOperationException("no database")) : inner.WriteAsync(write, connection, transaction, ct);
    }
}
