using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Alarms;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Notifications;

/// <summary>
/// A real host with the simulator forcing <c>door-0005</c> in a loop, an SMTP channel to a Mailpit server and a rule on the forced door whose
/// <c>Notify</c> action e-mails an address when the alarm is raised (spec NOT-I-004).
/// </summary>
public sealed class NotificationsNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    public const string Rule = "it.notify.email";

    public const string Address = "ops@site.test";

    private MailpitContainer? _mailpit;

    internal MailpitContainer Mailpit => _mailpit ?? throw new InvalidOperationException("Mailpit is not started.");

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        _mailpit = await MailpitContainer.StartAsync(null, ct);
        await PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["scenario"] = AlarmActionNodeFixture.Scenario }, ct);

        using var channel = await admin.PostAsJsonAsync("api/v1/notification-channels", new
        {
            document = new
            {
                instanceId = "email-default",
                kind = "email",
                email = new { host = _mailpit.Host, port = _mailpit.SmtpPort, from = "alerts@watchpoint.test", security = "none", allowInsecure = true },
            },
        }, ct);
        if (!channel.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"POST notification-channels failed ({(int)channel.StatusCode}): {await channel.Content.ReadAsStringAsync(ct)}");
        }

        using var parameters = JsonDocument.Parse($$$"""{"channels":["email"],"recipients":[{"address":{"channel":"email","value":"{{{Address}}}"}}]}""");
        await AlarmActionNodeFixture.CreateRuleAsync(admin, new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = Rule,
            Name = LocalizedName.Of("Door forced (notify)"),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            Priority = 50,
            Lifecycle = new LifecyclePolicy(),
            Actions = [new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Notify, parameters.RootElement.Clone())],
        }, ct);
    }

    protected override async ValueTask DisposeExtrasAsync()
    {
        if (_mailpit is not null)
        {
            await _mailpit.DisposeAsync();
        }
    }
}

/// <summary>Simulator alarm → e-mail → status records on the alarm timeline, through a real host (spec NOT-I-004).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "NOT")]
[Collection(SerialHostProcesses.Name)]
public sealed class NotificationsHostIntegrationTests(NotificationsNodeFixture node) : IClassFixture<NotificationsNodeFixture>
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NOT_I_004_Simulator_alarm_sends_an_email_and_status_records_reach_the_alarm_history()
    {
        using var admin = node.Client(await node.SignInAsync("desktop", Ct));

        AlarmDto? alarm = null;
        await ApiNodeFixture.PollAsync(async () =>
            (alarm = (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmActionNodeFixture.Json, Ct))!
                .FirstOrDefault(a => a.RuleKey == NotificationsNodeFixture.Rule)) is not null,
            _wait, "the forced door raises the alarm with the notify action", Ct);

        JsonNode? mail = null;
        await ApiNodeFixture.PollAsync(async () =>
            (mail = (await node.Mailpit.MessagesAsync(Ct)).FirstOrDefault(m => m!["To"]![0]!["Address"]!.GetValue<string>() == NotificationsNodeFixture.Address)) is not null,
            _wait, "the e-mail reaches the SMTP server", Ct);
        mail!["Subject"]!.GetValue<string>().ShouldContain("[Critical]");

        JsonArray timeline = [];
        await ApiNodeFixture.PollAsync(async () =>
        {
            timeline = JsonNode.Parse(await admin.GetStringAsync($"api/v1/alarms/{alarm!.Id}", Ct))!["timeline"]!.AsArray();
            return timeline.Any(e => e!["kind"]!.GetValue<string>() == "alarm.notificationStatus");
        }, _wait, "the notification status is on the alarm timeline (HIS)", Ct);

        var status = timeline.First(e => e!["kind"]!.GetValue<string>() == "alarm.notificationStatus")!["body"]!;
        status["status"]!.GetValue<string>().ShouldBe("sent");
        status["channel"]!.GetValue<string>().ShouldBe("email");
        status["recipientLabel"]!.GetValue<string>().ShouldBe(NotificationsNodeFixture.Address);
        timeline.ShouldContain(e => e!["kind"]!.GetValue<string>() == "alarm.raised");

        var messages = JsonNode.Parse(await admin.GetStringAsync($"api/v1/notifications/messages?alarmId={alarm!.Id}", Ct))!["items"]!.AsArray();
        messages.Single()!["status"]!.GetValue<string>().ShouldBe("sent");
    }
}
