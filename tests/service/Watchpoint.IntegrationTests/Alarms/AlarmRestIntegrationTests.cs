using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>The alarm REST endpoints through a real host (spec ALM §8).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmRestIntegrationTests(AlarmDesktopNodeFixture node) : IClassFixture<AlarmDesktopNodeFixture>
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> AdminAsync() => node.Client(await node.SignInAsync("desktop", Ct));

    private static async Task<AlarmDto> OpenForcedAsync(HttpClient admin)
    {
        AlarmDto? found = null;
        await ApiNodeFixture.PollAsync(async () =>
            (found = (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!
                .FirstOrDefault(a => a.RuleKey == "it.analog.high" || a.RuleKey == "it.forced.nogrant")) is not null, _wait, "an open alarm", Ct);
        return found!;
    }

    [Fact]
    public async Task ALM_I_015_Counters_list_the_active_alarms()
    {
        using var admin = await AdminAsync();
        await OpenForcedAsync(admin);

        using var response = await admin.GetAsync("api/v1/alarms/counters", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ALM_I_016_Unknown_alarm_is_not_found()
    {
        using var admin = await AdminAsync();

        using var response = await admin.PostAsync($"api/v1/alarms/{Guid.NewGuid()}/acknowledge", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ALM_I_017_Comment_is_added_to_the_alarm_timeline()
    {
        using var admin = await AdminAsync();
        var alarm = await OpenForcedAsync(admin);

        using var comment = await admin.PostAsJsonAsync($"api/v1/alarms/{alarm.Id}/comment", new { text = "checked on site" }, Ct);

        ((int)comment.StatusCode).ShouldBeLessThan(300);
        // The timeline is read from the history, which consumes the alarm records asynchronously.
        await ApiNodeFixture.PollAsync(async () => (await admin.GetStringAsync($"api/v1/alarms/{alarm.Id}", Ct)).Contains("checked on site", StringComparison.Ordinal), _wait, "the comment is in the timeline", Ct);
    }

    [Fact]
    public async Task ALM_I_029_A_comment_asked_for_again_because_the_answer_was_lost_is_there_once()
    {
        using var admin = await AdminAsync();
        var alarm = await OpenForcedAsync(admin);
        var key = Guid.NewGuid().ToString();

        await CommentAsync("the lock was changed", key);
        await CommentAsync("the lock was changed", key);
        await CommentAsync("the last one", Guid.NewGuid().ToString());

        List<string?> comments = [];
        await ApiNodeFixture.PollAsync(async () => (comments = [.. JsonNode.Parse(await admin.GetStringAsync($"api/v1/alarms/{alarm.Id}", Ct))!["timeline"]!.AsArray()
            .Select(e => e!["body"]!["detail"]?["text"]?.GetValue<string>())]).Contains("the last one"), _wait, "the comments are in the timeline", Ct);
        comments.Count(c => c == "the lock was changed").ShouldBe(1);

        async Task CommentAsync(string text, string idempotencyKey)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/v1/alarms/{alarm.Id}/comment") { Content = JsonContent.Create(new { text }) };
            request.Headers.Add("Idempotency-Key", idempotencyKey);
            using var response = await admin.SendAsync(request, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task ALM_I_025_The_timeline_names_the_actor_and_the_workstation_of_the_session()
    {
        using var admin = await AdminAsync();
        using var workstation = await EnrolledWorkstation.EnrolAsync(admin, "Desk 7", node.DesktopPort, Ct);
        using var signedIn = await workstation.Desktop.PostAsJsonAsync("api/v1/auth/desktop/sign-in",
            new { login = "admin", password = "Dev-Watchpoint-1!", clientKind = "desktop", clientInstanceId = "desk-" + Guid.NewGuid().ToString("N") }, Ct);
        using var client = node.Client(JsonNode.Parse(await signedIn.Content.ReadAsStringAsync(Ct))!["accessToken"]!.GetValue<string>());
        client.DefaultRequestHeaders.Add("X-Workstation", "somebody else's");
        var alarm = await OpenForcedAsync(client);
        using var comment = await client.PostAsJsonAsync($"api/v1/alarms/{alarm.Id}/comment", new { text = "seen from desk 7" }, Ct);
        ((int)comment.StatusCode).ShouldBeLessThan(300);

        JsonNode? entry = null;
        await ApiNodeFixture.PollAsync(async () => (entry = JsonNode.Parse(await client.GetStringAsync($"api/v1/alarms/{alarm.Id}", Ct))!["timeline"]!.AsArray()
            .FirstOrDefault(e => e!["body"]!["detail"]?["text"]?.GetValue<string>() == "seen from desk 7")) is not null, _wait, "the comment is in the timeline", Ct);

        var me = JsonNode.Parse(await client.GetStringAsync("api/v1/auth/me", Ct))!;
        entry!["actorUserName"]!.GetValue<string>().ShouldBe((me["user"] ?? me)["displayName"]!.GetValue<string>());
        entry["body"]!["workstation"]!.GetValue<string>().ShouldBe(workstation.Id, "from the session, not from the header");
        entry["actorWorkstationName"]!.GetValue<string>().ShouldBe("Desk 7");
        entry["actorWorkstationVerified"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_I_027_The_name_of_a_workstation_without_certificate_shows_as_not_verified()
    {
        using var admin = await AdminAsync();
        using var enrolled = await EnrolledWorkstation.EnrolAsync(admin, "Desk 8", node.DesktopPort, Ct);
        object Body(string name) => new { login = "admin", password = "Dev-Watchpoint-1!", clientKind = "desktop", clientInstanceId = "desk-" + Guid.NewGuid().ToString("N"), workstationName = name };
        using var anonymous = node.Client();
        using var refused = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in", Body("Desk\u202e8"), Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // The same name as the enrolled one: still not that workstation.
        using var signedIn = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in", Body("Desk 8"), Ct);
        var tokens = JsonNode.Parse(await signedIn.Content.ReadAsStringAsync(Ct))!;
        using var client = node.Client(tokens["accessToken"]!.GetValue<string>());
        var alarm = await OpenForcedAsync(client);
        using var comment = await client.PostAsJsonAsync($"api/v1/alarms/{alarm.Id}/comment", new { text = "seen from desk 8" }, Ct);
        ((int)comment.StatusCode).ShouldBeLessThan(300);

        JsonNode? entry = null;
        await ApiNodeFixture.PollAsync(async () => (entry = JsonNode.Parse(await client.GetStringAsync($"api/v1/alarms/{alarm.Id}", Ct))!["timeline"]!.AsArray()
            .FirstOrDefault(e => e!["body"]!["detail"]?["text"]?.GetValue<string>() == "seen from desk 8")) is not null, _wait, "the comment is in the timeline", Ct);
        entry!["actorWorkstationName"]!.GetValue<string>().ShouldBe("Desk 8");
        entry["actorWorkstationVerified"]!.GetValue<bool>().ShouldBeFalse();
        entry["body"]!["workstation"].ShouldBeNull();

        // The list of sessions says the same, and names the enrolled workstation of a verified session.
        using var desktop = await enrolled.Desktop.PostAsJsonAsync("api/v1/auth/desktop/sign-in", Body("Another name"), Ct);
        var verified = JsonNode.Parse(await desktop.Content.ReadAsStringAsync(Ct))!["sessionId"]!.GetValue<string>();
        var sessions = JsonNode.Parse(await admin.GetStringAsync("api/v1/sessions?all=true", Ct))!["items"]!.AsArray();
        (string?, bool) Shown(string id) => sessions.Single(s => s!["id"]!.GetValue<string>() == id) is { } s ? (s["workstationName"]?.GetValue<string>(), s["workstationVerified"]!.GetValue<bool>()) : default;
        Shown(tokens["sessionId"]!.GetValue<string>()).ShouldBe(("Desk 8", false));
        Shown(verified).ShouldBe(("Desk 8", true));
    }

    [Fact]
    public async Task ALM_I_018_Rule_validation_reports_diagnostics_without_saving()
    {
        using var admin = await AdminAsync();
        var invalid = AlarmNodeFixture.ForcedDoorRule() with
        {
            Key = "it.invalid",
            Trigger = new RuleTrigger.OnEvent(["no.such.kind"], null, new EndMode.Manual()),
        };

        using var validated = await admin.PostAsJsonAsync("api/v1/alarm-rules/validate", invalid, AlarmNodeFixture.Json, Ct);

        validated.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await validated.Content.ReadAsStringAsync(Ct)).ShouldContain("event_kind_unknown");
        (await admin.GetStringAsync("api/v1/alarm-rules", Ct)).ShouldNotContain("it.invalid");
    }

    [Fact]
    public async Task ALM_I_019_Rule_creation_is_refused_with_diagnostics_for_an_empty_scope()
    {
        using var admin = await AdminAsync();
        var rule = AlarmNodeFixture.ForcedDoorRule() with { Id = AlarmRuleId.New(), Key = "it.noscope", Scope = new RuleScope(), Name = LocalizedName.Of("x") };

        using var created = await admin.PostAsJsonAsync("api/v1/alarm-rules", rule, AlarmNodeFixture.Json, Ct);

        created.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await created.Content.ReadAsStringAsync(Ct)).ShouldContain("scope_empty");
    }

    [Fact]
    public async Task ALM_I_020_Alarm_endpoints_require_authentication()
    {
        using var anonymous = node.Client();

        using var response = await anonymous.GetAsync("api/v1/alarms", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ALM_I_026_A_closed_alarm_is_found_in_the_history_of_its_device_with_its_timeline()
    {
        using var admin = await AdminAsync();
        AlarmDto? raised = null;
        await ApiNodeFixture.PollAsync(async () =>
            (raised = (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!
                .FirstOrDefault(a => a.RuleKey == "it.door.forced" && a.AcknowledgedAt is null)) is not null, _wait, "a forced-door alarm", Ct);
        using (var ack = await admin.PostAsync($"api/v1/alarms/{raised!.Id}/acknowledge", null, Ct))
        {
            ack.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture));
        var window = $"from={Iso(raised.RaisedAt.AddDays(-300))}&to={Iso(raised.RaisedAt.AddDays(1))}";
        System.Text.Json.Nodes.JsonNode? item = null;
        await ApiNodeFixture.PollAsync(async () =>
        {
            var page = await admin.GetFromJsonAsync<System.Text.Json.Nodes.JsonNode>($"api/v1/history/alarms?device={raised.Device}&state=closed&{window}", Ct);
            item = page!["items"]!.AsArray().FirstOrDefault(a => a!["id"]!.GetValue<string>() == raised.Id.ToString());
            return item is not null;
        }, _wait, "the closed alarm in the history of its device", Ct);
        item!["ruleKey"]!.GetValue<string>().ShouldBe("it.door.forced");
        item["ruleName"].ShouldNotBeNull();
        item["acknowledgedAt"].ShouldNotBeNull();
        item["acknowledgedByName"].ShouldNotBeNull();
        item["closedAt"].ShouldNotBeNull();

        var detail = await admin.GetFromJsonAsync<System.Text.Json.Nodes.JsonNode>(
            $"api/v1/history/alarms/{raised.Id}?raisedAt={Uri.EscapeDataString(item["raisedAt"]!.GetValue<string>())}", Ct);
        detail!["alarm"]!["state"]!.GetValue<string>().ShouldBe("closed");
        detail["timeline"]!.AsArray().Select(e => e!["kind"]!.GetValue<string>()).ShouldContain("alarm.raised");
        detail["timeline"]!.AsArray().Single(e => e!["kind"]!.GetValue<string>() == "alarm.acknowledged")!["actorUserName"].ShouldNotBeNull();

        // Another time is another alarm; a request without a time range is refused, and so is a long one without a device.
        (await StatusAsync($"api/v1/history/alarms/{raised.Id}?raisedAt={Iso(raised.RaisedAt.AddSeconds(-5))}")).ShouldBe(HttpStatusCode.NotFound);
        (await StatusAsync($"api/v1/history/alarms/{raised.Id}")).ShouldBe(HttpStatusCode.BadRequest);
        (await StatusAsync($"api/v1/history/alarms?device={raised.Device}")).ShouldBe(HttpStatusCode.BadRequest);
        (await StatusAsync($"api/v1/history/alarms?{window}")).ShouldBe(HttpStatusCode.BadRequest);

        async Task<HttpStatusCode> StatusAsync(string path)
        {
            using var response = await admin.GetAsync(path, Ct);
            return response.StatusCode;
        }
    }
}

/// <summary>The node of <see cref="AlarmNodeFixture"/> with an https address too, hence with the desktop certificate sign-in port.</summary>
public sealed class AlarmDesktopNodeFixture(PostgresContainerFixture postgres) : AlarmNodeFixture(postgres)
{
    internal int DesktopPort { get; } = TestPorts.Free();

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        base.Configure(sections);
        sections["Http"] = new JsonObject
        {
            ["Urls"] = new JsonArray($"http://127.0.0.1:{TestPorts.Free()}", $"https://127.0.0.1:{TestPorts.Free()}"),
            ["DesktopSignIn"] = new JsonObject { ["Port"] = DesktopPort },
        };
    }
}
