using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class ModuleConfigIntegrationTests
{
    private static readonly string[] _flowPermissions = ["config.automations.view", "config.automations.edit", "config.publish"];

    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_009_An_automation_publishes_with_its_rights_reloads_and_rolls_back()
    {
        await using var node = await StartAsync("aut009", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new RightsModule(),
            new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var editor = await UserAsync(node, "flows", administrator: false);
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(editor, [.. _flowPermissions.Select(p =>
            new RightGrant(RightGrantId.New(), editor, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        var robot = Guid.CreateVersion7();
        var nights = Guid.CreateVersion7();
        var flow = Guid.CreateVersion7();
        string Flow(string mode, bool enabled = true) => $$$"""
            {"key":"door-forced","name":{"default":"Door forced"},"enabled":{{{(enabled ? "true" : "false")}}},"identity":"{{{robot}}}",
             "trigger":{"kind":"event","events":["doorPosition.forced"],"scope":{"types":["ac.door"]},"condition":"inSchedule('nights')"},
             "concurrency":{"policy":"queue"},
             "nodes":[{"id":"lock","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"{{{mode}}}"}}]}
            """;
        await PublishAsync(node, admin,
            ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""),
            ("scheduling.calendar", nights, EntryOperation.Create, """{"key":"nights","name":{"default":"Nights"}}"""));

        // The robot has no right yet; what is wrong is said while editing.
        var refused = await DraftAsync(node, admin, ("automations.automation", flow, EntryOperation.Create, Flow("unlocked")));
        refused.Problems.ShouldContain(p => p.Code == AutomationErrors.IdentityMissingRights && p.Severity == ProblemSeverity.Error);
        (await TryPublishAsync(node, refused)).IsSuccess.ShouldBeFalse();

        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"commands.doorMode.setMode","scope":{"everything":true}}]}"""));
        await PublishAsync(node, admin, ("automations.automation", flow, EntryOperation.Create, Flow("unlocked")));
        (await node.ScalarAsync<long>("SELECT version FROM wp_automations.definitions WHERE key = 'door-forced'", Ct)).ShouldBe(1);

        // Somebody without the rights of the robot cannot let it act, a critical command needs a proof, and switching off needs neither.
        (await DraftAsync(node, editor, ("automations.automation", flow, EntryOperation.Update, Flow("normal")))).Problems.ShouldContain(p => p.Code == AutomationErrors.IdentityDelegation);
        (await TryPublishAsync(node, await DraftAsync(node, admin, ("automations.automation", flow, EntryOperation.Update, Flow("lockedDown"))))).Error.Code.Value.ShouldBe("identity.stepup.required");
        await PublishAsync(node, editor, ("automations.automation", flow, EntryOperation.Update, Flow("lockedDown", enabled: false)));

        // What the automation needs stays.
        (await DraftAsync(node, admin, ("identity.user", robot, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceInUse);
        (await DraftAsync(node, admin, ("scheduling.calendar", nights, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == "scheduling.calendar.in_use");

        await node.RestartAsync(Ct);
        var stored = (await node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find("automations.automation")!.LoadAsync(flow, Ct))!;
        stored.Version.ShouldBe(2);
        stored.Content.GetProperty("enabled").GetBoolean().ShouldBeFalse();

        await RollbackAsync(node, admin, await node.ScalarAsync<long>("SELECT max(version) FROM wp_config.versions", Ct));
        stored = (await node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find("automations.automation")!.LoadAsync(flow, Ct))!;
        stored.Content.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        stored.Content.GetProperty("nodes")[0].GetProperty("arguments").GetProperty("mode").GetString().ShouldBe("unlocked");

        await PublishAsync(node, admin, ("automations.automation", flow, EntryOperation.Delete, null));
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_automations.definitions", Ct)).ShouldBe(0);
    }
}
