using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Default rules from type templates (spec ALM §4.4, §15).</summary>
public sealed class TemplateInstallerTests : IDisposable
{
    private static readonly RuleTrigger _forced = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());
    private readonly Harness _h = new();
    private readonly InMemoryAlarmRuleStore _store = new();
    private readonly TemplateStates _states;
    private readonly AlarmRuleService _service;
    private readonly Demand _demand = new();
    private readonly Templates _templates = new();
    private readonly TemplateInstaller _installer;

    public TemplateInstallerTests()
    {
        _states = new TemplateStates(_store);
        _service = new AlarmRuleService(_store, _h.Compiler, new RuleSet(), _h.Overrides, _states);
        _installer = new TemplateInstaller(_demand, [_templates], _service, _states, NullLogger<TemplateInstaller>.Instance);
        _templates.Rules.Add(Harness.Rule(_forced, key: "std.ac.door.forced") with { Priority = 200 });
        _templates.Rules.Add(Harness.Rule(new RuleTrigger.OnEvent(["sysevent:identity.breakGlassUsed"], null, new EndMode.Immediate()), key: "std.system.breakGlass",
            scope: new RuleScope(System: true), priority: 10));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _installer.Dispose();
        _service.Dispose();
        _states.Dispose();
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_111_Templates_installed_when_first_device_of_a_type_exists()
    {
        _installer.Request();
        await _installer.Background;
        _service.List().ShouldBeEmpty("before the start-up installation, requests are ignored");

        (await _installer.InstallAsync(Ct)).ShouldBe(["std.system.breakGlass"], "no door yet");

        // The registry gets its first door: the trigger asks for an installation in the background.
        _demand.Keys.Add("std.ac.door.forced");
        _installer.Request();
        await _installer.Background;

        var rule = _service.List().Single(r => r.TemplateKey == "std.ac.door.forced");
        rule.Key.ShouldBe("std.ac.door.forced");
        rule.Enabled.ShouldBeTrue();
        rule.Priority.ShouldBe(200);

        // More devices of the type: still one site rule.
        _installer.Request();
        _installer.Request();
        await _installer.Background;
        _service.List().Count(r => r.TemplateKey == "std.ac.door.forced").ShouldBe(1);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_112_A_template_rule_deleted_by_a_user_is_recorded_as_dismissed_and_never_re_created()
    {
        _demand.Keys.Add("std.ac.door.forced");
        await _installer.InstallAsync(Ct);
        var rule = _service.List().Single(r => r.TemplateKey == "std.ac.door.forced");

        (await _service.DeleteAsync(rule.Id, Ct)).IsSuccess.ShouldBeTrue();

        (await _installer.InstallAsync(Ct)).ShouldBeEmpty();
        _service.List().ShouldNotContain(r => r.TemplateKey == "std.ac.door.forced");

        // Recorded in the store: a restarted node does not re-create it either.
        using var restarted = new TemplateStates(_store);
        (await restarted.GetAsync(Ct))["std.ac.door.forced"].Dismissed.ShouldBeTrue();
        using var service = new AlarmRuleService(_store, _h.Compiler, new RuleSet(), _h.Overrides, restarted);
        await service.LoadAsync(Ct);
        using var installer = new TemplateInstaller(_demand, [_templates], service, restarted, NullLogger<TemplateInstaller>.Instance);
        (await installer.InstallAsync(Ct)).ShouldBeEmpty();

        // Deleting a rule that is not from a template dismisses nothing.
        var own = (await _service.SaveAsync(Harness.Rule(_forced, key: "site.own"), create: true, Ct)).Value;
        await _service.DeleteAsync(own.Id, Ct);
        (await _states.GetAsync(Ct)).Keys.ShouldBe(["std.ac.door.forced", "std.system.breakGlass"], ignoreOrder: true);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_113_Template_changes_flagged_rule_not_modified()
    {
        _demand.Keys.Add("std.ac.door.forced");
        await _installer.InstallAsync(Ct);
        var installed = _service.List().Single(r => r.TemplateKey == "std.ac.door.forced");
        TemplateStates.Changed(await _states.GetAsync(Ct), Template("std.ac.door.forced")).ShouldBeFalse();

        // A user edit is not a template change.
        var edited = (await _service.SaveAsync(installed with { Priority = 77 }, create: false, Ct)).Value;
        TemplateStates.Changed(await _states.GetAsync(Ct), Template("std.ac.door.forced")).ShouldBeFalse();

        // A new version of the standard library changes the template.
        _templates.Rules[0] = Template("std.ac.door.forced") with { Priority = 150, StartDelay = TimeSpan.FromSeconds(5) };
        (await _installer.InstallAsync(Ct)).ShouldBeEmpty();

        TemplateStates.Changed(await _states.GetAsync(Ct), Template("std.ac.door.forced")).ShouldBeTrue();
        var rule = _service.List().Single(r => r.TemplateKey == "std.ac.door.forced");
        rule.ShouldBe(edited, "the site rule is never modified by its template");
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_114_System_templates_always_installed()
    {
        // No device type asks for anything: the system templates are installed all the same.
        (await _installer.InstallAsync(Ct)).ShouldBe(["std.system.breakGlass"]);
        var rule = _service.List().ShouldHaveSingleItem();
        rule.TemplateKey.ShouldBe("std.system.breakGlass");
        rule.Scope.System.ShouldBeTrue();
        _h.Compiler.Compile(rule).Problems.ShouldBeEmpty();

        // The standard library has the three system templates of ALM §4.4.
        new StandardRuleTemplates().Templates.Where(t => t.Scope.System).Select(t => t.Key)
            .ShouldBe(["std.system.accountLocked", "std.system.breakGlass", "std.system.connectionFaulted"]);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_339_A_template_that_is_off_is_installed_off()
    {
        // As the one for degraded network targets: an administrator finds it in the list and switches it on.
        _templates.Rules.Add(Template("std.ac.door.forced") with { Key = "pkg.off", Enabled = false });
        _demand.Keys.Add("pkg.off");

        (await _installer.InstallAsync(Ct)).ShouldContain("pkg.off");

        var rule = _service.List().Single(r => r.Key == "pkg.off");
        rule.Enabled.ShouldBeFalse();
        (await _service.SaveAsync(rule with { Enabled = true }, create: false, Ct)).IsSuccess.ShouldBeTrue();
        await _installer.InstallAsync(Ct);
        _service.List().Single(r => r.Key == "pkg.off").Enabled.ShouldBeTrue("what the administrator switched stays");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("layer", "U")]
    public async Task ALM_U_346_The_rules_of_a_new_type_are_in_force_before_its_first_device_reports(bool cluster)
    {
        await _installer.InstallAsync(Ct);
        using var provider = TemplateTests.StandardLibrary();
        var time = new TestClock();
        var rules = new DefaultAlarmRules(_installer, provider.GetRequiredService<ITypeCatalog>(), time, new Revisions(cluster));
        _demand.Keys.Add("std.ac.door.forced");

        // A type without standard rules asks for nothing.
        await rules.EnsureAsync([TypeId.FromTrusted("no.such.type")], Ct);
        _service.List().ShouldNotContain(r => r.Key == "std.ac.door.forced");

        var ready = rules.EnsureAsync([TypeId.FromTrusted("ac.door")], Ct);
        if (cluster)
        {
            await Eventually.UntilAsync(() => time.TimersCreated > 0, because: "the other nodes read the rule meanwhile", ct: Ct);
            _service.List().ShouldContain(r => r.Key == "std.ac.door.forced");
            ready.IsCompleted.ShouldBeFalse();
            time.Advance(DefaultAlarmRules.OtherNodes);
        }

        await ready.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _service.List().ShouldContain(r => r.Key == "std.ac.door.forced");

        // The next connection with the type waits for nothing.
        rules.EnsureAsync([TypeId.FromTrusted("ac.door")], Ct).IsCompletedSuccessfully.ShouldBeTrue();
    }

    private AlarmRule Template(string key) => _templates.Rules.Single(t => t.Key == key);

    private sealed class Demand : IDefaultRuleDemand
    {
        public List<string> Keys { get; } = [];

        public IReadOnlyList<string> TemplateKeys() => [.. Keys];
    }

    private sealed class Templates : IAlarmRuleTemplateSource
    {
        public List<AlarmRule> Rules { get; } = [];

        IReadOnlyList<AlarmRule> IAlarmRuleTemplateSource.Templates => [.. Rules];
    }

    private sealed class Revisions(bool cluster) : IConfigurationRevisions
    {
        public bool HasOtherNodes => cluster;

        public IReadOnlyList<string> Behind => [];

        public void Start()
        {
        }

        public Task<IPublishRevisions> CatchUpAsync(IReadOnlyCollection<string> parts, CancellationToken ct) => throw new NotSupportedException();
    }
}
