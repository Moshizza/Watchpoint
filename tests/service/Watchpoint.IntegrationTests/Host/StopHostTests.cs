using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Alarms;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Notifications;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>A whole node with its own event log server is stopped while something is under way outside (spec HST §5.3, #924).</summary>
[Trait("layer", "I")]
[Trait("spec", "HST")]
[Collection(SerialHostProcesses.Name)]
public sealed class StopHostTests(PostgresContainerFixture postgres)
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HST_I_018_A_message_and_a_command_under_way_when_the_node_stops_are_noted_and_not_sent_again()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("SIGTERM: see Architecture/tests/real-machines.md for Windows.");
        }

        await using var gateway = await SmsGateway.StartAsync(Ct);
        await using var node = new StoppedNodeFixture(postgres);
        await node.InitializeAsync();
        using var admin = node.Client(node.AdminToken);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Answers = answer.Task;
        using var channel = await admin.PostAsJsonAsync("api/v1/notification-channels", new
        {
            document = new ChannelDocument("sms-1", ChannelKind.Sms, true, Sms: gateway.Settings),
            secrets = new Dictionary<string, string> { ["/sms/secret"] = "key-value", ["/sms/signingSecret"] = "signing-value" },
        }, AlarmActionNodeFixture.Json, Ct);
        channel.StatusCode.ShouldBe(HttpStatusCode.Created, await channel.Content.ReadAsStringAsync(Ct));
        using var parameters = JsonDocument.Parse("""{"channels":["sms"],"recipients":[{"address":{"channel":"sms","value":"+212600000001"}}]}""");
        await AlarmActionNodeFixture.CreateRuleAsync(admin, new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "it.stop.sms",
            Name = LocalizedName.Of("Door forced (stop)"),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            Priority = 50,
            Lifecycle = new LifecyclePolicy(),
            Actions = [new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Notify, parameters.RootElement.Clone())],
        }, Ct);

        // The provider has the message, then the door has the command: neither has answered.
        await ApiNodeFixture.PollAsync(() => Task.FromResult(!gateway.Taken.IsEmpty), _limit, "the provider has a message", Ct);
        gateway.Taken.TryPeek(out var taken).ShouldBeTrue();
        var message = taken!["id"]!.GetValue<string>();
        var door = JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?type=ac.door&limit=1", Ct))!["items"]![0]!["id"]!.GetValue<string>();
        async Task<(HttpStatusCode Status, string Body)> OpenAsync()
        {
            using var sent = await admin.PostAsJsonAsync("api/v1/commands", new { target = new { deviceId = door }, command = "openable.open", arguments = new { } }, Ct);
            return (sent.StatusCode, await sent.Content.ReadAsStringAsync(Ct));
        }

        var (status, body) = await OpenAsync();
        status.ShouldBe(HttpStatusCode.Accepted, body);
        var command = JsonNode.Parse(body)!["id"]!.GetValue<string>();
        await ApiNodeFixture.PollAsync(async () => await StateAsync(admin, command) == "dispatched", _limit, "the door has the command", Ct);

        var refused = (Status: default(HttpStatusCode), Body: string.Empty);
        var stopping = Stopwatch.StartNew();
        node.Host.RequestStop();
        await ApiNodeFixture.PollAsync(async () => (refused = await OpenAsync()).Status == HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(2), "a node that stops takes no other command", Ct);
        JsonNode.Parse(refused.Body)!["code"]!.GetValue<string>().ShouldBe("api.node.not_ready");
        node.Host.RequestStop(); // a second signal does not cut it short
        answer.SetResult();
        await node.Host.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(55), Ct);
        stopping.Stop();
        node.Host.ExitCode.ShouldBe(0, node.Host.StoppedDescription());
        stopping.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(35), "both ended within some seconds");

        // The next start knows how both ended.
        await node.RestartHostAsync(Ct);
        using var after = node.Client(node.AdminToken);
        (await StateAsync(after, command)).ShouldBeOneOf("succeeded", "verified"); // verified: the door also said that it is open
        var row = JsonNode.Parse(await after.GetStringAsync("api/v1/notifications/messages?channel=Sms", Ct))!["items"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == message)!;
        row["status"]!.GetValue<string>().ShouldBe("sent");
        await ApiNodeFixture.PollAsync(async () => JsonNode.Parse(await after.GetStringAsync($"api/v1/alarms/{row["alarmId"]!.GetValue<string>()}", Ct))!["timeline"]!.AsArray()
            .Any(e => e!["kind"]!.GetValue<string>() == "alarm.notificationStatus" && e["body"]!["status"]!.GetValue<string>() == "sent"), _limit, "the alarm says that the message was sent", Ct);
        gateway.Taken.Count(m => m["id"]!.GetValue<string>() == message).ShouldBe(1, "it was not sent again");
    }

    private static async Task<string> StateAsync(HttpClient client, string command) =>
        JsonNode.Parse(await client.GetStringAsync("api/v1/commands/" + command, Ct))!["state"]!.GetValue<string>();

    /// <summary>The node of the API tests with its own bundled server, which ends with the node, and doors that take three seconds.</summary>
    private sealed class StoppedNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres), IAsyncDisposable
    {
        private protected override async Task<HostProcess> StartHostAsync(Dictionary<string, JsonNode> sections, string data, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.Combine(data, "bin"));
            File.Copy(await NatsServerBinary.GetAsync(ct), Path.Combine(data, "bin", NatsServerBinary.FileName));
            sections["Nats"] = new JsonObject { ["Mode"] = "Bundled", ["Port"] = TestPorts.Free(), ["ClusterPort"] = TestPorts.Free(), ["DiskMarginMb"] = 16 };
            sections["Log"] = new JsonObject { ["MaxBytes"] = "1GB" };
            return HostProcess.Start("stopped", sections, null, data);
        }

        protected override Task AfterReadyAsync(HttpClient admin, CancellationToken ct) =>
            PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["scenario"] = AlarmActionNodeFixture.Scenario, ["commandLatency"] = "PT3S" }, ct);
    }
}
