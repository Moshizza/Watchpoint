using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationConfigIntegrationTests
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_017_The_clock_and_a_maintenance_period_start_automations()
    {
        await using var node = await StartAsync("aut017", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new MaintenanceModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var guard = await UserAsync(node, "guard", administrator: false);
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(guard, [new RightGrant(RightGrantId.New(), guard, PermissionCode.FromTrusted(AutomationPermissions.View), GrantScope.All, null,
            GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin)], Ct);
        var (robot, hall, minute, period) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin,
            ("registry.location", hall, EntryOperation.Create, $$"""{"name":{"default":"Hall"},"kind":"zone","parentId":"{{node.Root.Value}}"}"""),
            ("identity.user", robot, EntryOperation.Create, """{"login":"clock","displayName":"Clock","kind":"script","authSource":"none"}"""));
        string Document(string key, string trigger, string message) => $$$"""
            {"key":"{{{key}}}","name":{"default":"{{{key}}}"},"identity":"{{{robot}}}","location":"{{{hall}}}","trigger":{{{trigger}}},"concurrency":{"policy":"parallel"},
             "nodes":[{"id":"end","type":"end","message":"{{{message}}}"}],"edges":[]}
            """;
        await PublishAsync(node, admin,
            ("automations.automation", minute, EntryOperation.Create, Document("minute", """{"kind":"schedule","when":"cron","cron":"* * * * *"}""", "{{trigger.time}}")),
            ("automations.automation", period, EntryOperation.Create, Document("period", """{"kind":"maintenance","changes":["started","ended"]}""", "{{trigger.change}}")));
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, "guard")).Value).Tokens.AccessToken);
        async Task<List<JsonElement>> RunsAsync(Guid automation) =>
            [.. (await http.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs?automation={automation}", ApiJson.Options, Ct)).GetProperty("items").EnumerateArray()];
        async Task<List<string?>> SaidAsync(Guid automation) => [.. (await RunsAsync(automation)).Where(r => r.GetProperty("status").GetString() == "succeeded").Select(r => r.GetProperty("message").GetString())];

        // A period of the whole site: it concerns the hall.
        var maintenance = node.Services.GetRequiredService<IMaintenanceService>();
        var scope = MaintenanceScope.OfLocations([node.Root]);
        var impact = (await maintenance.PreviewImpactAsync(scope, admin, Ct)).Value;
        var started = (await maintenance.StartAsync(new StartMaintenanceRequest(scope, "Planned upgrade", DateTimeOffset.UtcNow.AddHours(1), PauseNonSafetyAutomations: false,
            ImpactConfirmationToken: impact.ConfirmationToken), admin, Ct)).Value;
        await Eventually.UntilAsync(async () => (await SaidAsync(period)).SequenceEqual(["started"]), TimeSpan.FromSeconds(30), "it started", ct: Ct);
        (await maintenance.EndAsync(started.Id, admin, Ct)).IsSuccess.ShouldBeTrue();
        await Eventually.UntilAsync(async () => (await SaidAsync(period)).Order(StringComparer.Ordinal).SequenceEqual(["ended", "started"]), TimeSpan.FromSeconds(30), "it ended", ct: Ct);

        // The next full minute.
        await Eventually.UntilAsync(async () => (await RunsAsync(minute)).Count > 0, TimeSpan.FromSeconds(90), "a minute began", ct: Ct);
        var runs = await RunsAsync(minute);
        runs.Select(r => r.GetProperty("trigger").GetString()).Distinct().ShouldBe(["schedule"]);
        runs.Select(r => r.GetProperty("requestedAt").GetDateTimeOffset()).ShouldAllBe(t => t.Second == 0 && t.Millisecond == 0);
        runs.Count.ShouldBeLessThanOrEqualTo(2);
        (await RunsAsync(period)).Count.ShouldBe(2);
        node.Problems().Split(Environment.NewLine).Where(l => l.Contains("Automations", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();

        // The other two forms of a schedule reach the time triggers as they were meant.
        var (times, triggers) = (node.Services.GetRequiredService<IAutomationTimes>(), node.Services.GetRequiredService<ITimeTriggerService>());
        using var sunrise = times.Register("sunrise", new AutomationTimes.Sun(SunSide.Sunrise, TimeSpan.FromHours(1), 0, 0), "UTC", (_, _) => ValueTask.CompletedTask);
        using var sunset = times.Register("sunset", new AutomationTimes.Sun(SunSide.Sunset, TimeSpan.Zero, 0, 0), "UTC", (_, _) => ValueTask.CompletedTask);
        using var night = times.Register("night", new AutomationTimes.Cron("30 3 * * *"), "Asia/Tokyo", (_, _) => ValueTask.CompletedTask);
        triggers.NextFire("automations", "sunrise")!.Value.Hour.ShouldBeInRange(6, 7, "six o'clock at the equator, and an hour later");
        triggers.NextFire("automations", "sunset")!.Value.Hour.ShouldBeInRange(17, 18);
        triggers.NextFire("automations", "night")!.Value.UtcDateTime.TimeOfDay.ShouldBe(new TimeSpan(18, 30, 0));
    }
}
