using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Http;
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
    public async Task ALM_I_030_An_action_needs_its_right_for_the_place_of_the_alarm()
    {
        using var admin = await AdminAsync();
        var (mine, other) = await OnTwoDoorsAsync(admin);
        var here = new { devices = new[] { mine.Device!.Value } };
        object Grant(string permission, object scope, object? constraints = null) => new { permission, scope, constraints };
        var everywhere = new { everything = true };
        string[] actions = ["alarms.acknowledge", "alarms.comment", "alarms.transfer", "alarms.shelve", "alarms.close"];

        // Who sees every alarm and holds no right of an action does nothing: the endpoint refuses, whatever the alarm.
        var (viewer, viewerId) = await UserAsync(admin, "alarm-viewer", [Grant("alarms.view", everywhere)]);
        using (viewer)
        {
            foreach (var (path, body) in Actions(mine.Id, viewerId))
            {
                (await PostAsync(viewer, path, body)).Status.ShouldBe(HttpStatusCode.Forbidden, path);
            }
        }

        // The rights for one door only: the other alarm is seen and refused.
        var (guard, _) = await UserAsync(admin, "alarm-guard", [Grant("alarms.view", everywhere), .. actions.Select(a => Grant(a, here))]);
        using (guard)
        {
            foreach (var (path, body) in Actions(other.Id, viewerId).Where(a => a.Path != "api/v1/alarms/acknowledge"))
            {
                (await PostAsync(guard, path, body)).ShouldBe((HttpStatusCode.Forbidden, "alarms.forbidden"), path);
            }

            (await PostAsync(guard, $"api/v1/alarms/{mine.Id}/comment", new { text = "seen" })).Status.ShouldBe(HttpStatusCode.NoContent);
            (await PostAsync(guard, $"api/v1/alarms/{mine.Id}/transfer", new { user = viewerId })).Status.ShouldBe(HttpStatusCode.NoContent);
            using var batch = await guard.PostAsJsonAsync("api/v1/alarms/acknowledge", new { ids = new[] { other.Id, mine.Id } }, Ct);
            var results = JsonNode.Parse(await batch.Content.ReadAsStringAsync(Ct))!["results"]!.AsArray();
            results[0]!["error"]!["code"]!.GetValue<string>().ShouldBe("alarms.forbidden");
            (results[1]!["error"]?["code"]?.GetValue<string>() ?? "done").ShouldBeOneOf("done", "alarms.already_acknowledged");
        }

        // Who may see one door only: the other alarm is as one that does not exist, and is not given to them.
        var (local, localId) = await UserAsync(admin, "alarm-local", [Grant("alarms.view", here), .. actions.Select(a => Grant(a, everywhere))]);
        using (local)
        {
            (await PostAsync(local, $"api/v1/alarms/{other.Id}/comment", new { text = "seen" })).ShouldBe((HttpStatusCode.NotFound, "alarms.not_found"));
            (await PostAsync(admin, $"api/v1/alarms/{other.Id}/transfer", new { user = localId })).ShouldBe((HttpStatusCode.UnprocessableEntity, "alarms.transfer.target_cannot_see"));
        }

        // The range of priorities and the longest shelving come from the grant; both alarms have the priority 300.
        var (limited, limitedId) = await UserAsync(admin, "alarm-limited",
            [Grant("alarms.view", everywhere), Grant("alarms.comment", everywhere, new { priorityMin = 301, priorityMax = 1000 }), Grant("alarms.shelve", everywhere, new { maxDurationSeconds = 60 })]);
        using (limited)
        {
            (await PostAsync(limited, $"api/v1/alarms/{mine.Id}/comment", new { text = "seen" })).ShouldBe((HttpStatusCode.Forbidden, "alarms.forbidden"));
            await ReadsRightsAsync(limited, mine.Id, new { acknowledge = false, comment = false, transfer = false, shelve = true, maxShelveSeconds = 60, close = false, closeWithoutReport = false }, mayAcknowledge: false);
            await ReadsRightsAsync(admin, mine.Id, new { acknowledge = true, comment = true, transfer = true, shelve = true, maxShelveSeconds = 86400, close = true, closeWithoutReport = true }, mayAcknowledge: true);
            (await PostAsync(limited, $"api/v1/alarms/{mine.Id}/shelve", new { durationSeconds = 120, reason = "works" })).Code.ShouldBe("alarms.shelve.too_long");

            // A right taken away counts for the next action.
            var version = (await admin.GetFromJsonAsync<JsonNode>($"api/v1/users/{limitedId}/grants", Ct))!["version"]!.GetValue<long>();
            using var put = await admin.PutVersionedAsync($"api/v1/users/{limitedId}/grants", version, new { grants = new[] { Grant("alarms.view", everywhere) } }, Ct);
            put.IsSuccessStatusCode.ShouldBeTrue();
            (await PostAsync(limited, $"api/v1/alarms/{mine.Id}/shelve", new { durationSeconds = 30, reason = "works" })).Status.ShouldBe(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task ALM_I_032_The_priorities_of_a_grant_count_at_its_place_wherever_an_alarm_is_read()
    {
        using var admin = await AdminAsync();
        var (narrow, wide) = await OnTwoDoorsAsync(admin);
        object On(AlarmDto alarm) => new { devices = new[] { alarm.Device!.Value } };

        // The urgent ones on one door, all on the other; both alarms have the priority 300.
        var (reader, _) = await UserAsync(admin, "alarm-two-ranges",
        [
            new { permission = "alarms.view", scope = On(narrow), constraints = new { priorityMin = 1, priorityMax = 299 } },
            new { permission = "alarms.view", scope = On(wide) },
            new { permission = "alarms.comment", scope = new { everything = true } },
        ]);
        using (reader)
        {
            var open = (await reader.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!;
            open.ShouldContain(a => a.Id == wide.Id);
            open.ShouldAllBe(a => a.Device == wide.Device || (a.Device == narrow.Device && a.Priority < 300));
            using (var hidden = await reader.GetAsync($"api/v1/alarms/{narrow.Id}", Ct))
            {
                hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            }

            (await PostAsync(reader, $"api/v1/alarms/{narrow.Id}/comment", new { text = "seen" })).ShouldBe((HttpStatusCode.NotFound, "alarms.not_found"));
            (await PostAsync(reader, $"api/v1/alarms/{wide.Id}/comment", new { text = "seen" })).Status.ShouldBe(HttpStatusCode.NoContent);

            var counted = (await reader.GetFromJsonAsync<JsonNode>("api/v1/alarms/counters?minPriority=300", Ct))!;
            var listed = (await reader.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms?minPriority=300", AlarmNodeFixture.Json, Ct))!;
            listed.ShouldAllBe(a => a.Device == wide.Device);
            counted["active"]!.GetValue<int>().ShouldBe(listed.Count);

            // The history, for who sees all and for the reader.
            static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture));
            var path = $"api/v1/history/alarms?from={Iso(narrow.RaisedAt.AddHours(-1))}&to={Iso(narrow.RaisedAt.AddHours(1))}&limit=200&minPriority=300";
            async Task<List<Guid>> HistoryAsync(HttpClient client) => [.. (await client.GetFromJsonAsync<JsonNode>(path, Ct))!["items"]!.AsArray().Select(a => a!["id"]!.GetValue<Guid>())];
            await ApiNodeFixture.PollAsync(async () => (await HistoryAsync(admin)).Intersect([narrow.Id, wide.Id]).Count() == 2, _wait, "both alarms are in the history", Ct);
            var past = await HistoryAsync(reader);
            past.ShouldContain(wide.Id);
            past.ShouldNotContain(narrow.Id);
        }
    }

    /// <summary>What the details and the list tell the interface about the rights of the reader.</summary>
    private static async Task ReadsRightsAsync(HttpClient reader, Guid alarm, object rights, bool mayAcknowledge)
    {
        var detail = (await reader.GetFromJsonAsync<JsonNode>($"api/v1/alarms/{alarm}", Ct))!;
        JsonNode.DeepEquals(detail["rights"], JsonSerializer.SerializeToNode(rights)).ShouldBeTrue(detail["rights"]?.ToJsonString());
        (await reader.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!.Single(a => a.Id == alarm).MayAcknowledge.ShouldBe(mayAcknowledge);
    }

    private static IEnumerable<(string Path, object? Body)> Actions(Guid alarm, Guid user) =>
    [
        ("api/v1/alarms/acknowledge", new { ids = new[] { alarm } }),
        ($"api/v1/alarms/{alarm}/acknowledge", null),
        ($"api/v1/alarms/{alarm}/comment", new { text = "seen" }),
        ($"api/v1/alarms/{alarm}/transfer", new { user }),
        ($"api/v1/alarms/{alarm}/take", null),
        ($"api/v1/alarms/{alarm}/shelve", new { durationSeconds = 60, reason = "works" }),
        ($"api/v1/alarms/{alarm}/unshelve", null),
        ($"api/v1/alarms/{alarm}/close", new { report = "done" }),
        ($"api/v1/alarms/{alarm}/procedure/call", new { value = "done" }),
    ];

    private static async Task<(HttpStatusCode Status, string? Code)> PostAsync(HttpClient client, string path, object? body)
    {
        using var response = body is null ? await client.PostAsync(path, null, Ct) : await client.PostAsJsonAsync(path, body, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text)?["code"]?.GetValue<string>());
    }

    /// <summary>An alarm that stays open on each of two doors.</summary>
    private static async Task<(AlarmDto First, AlarmDto Second)> OnTwoDoorsAsync(HttpClient admin)
    {
        List<AlarmDto> open = [];
        await ApiNodeFixture.PollAsync(async () => (open = [.. (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!
            .Where(a => a.RuleKey == "it.forced.nogrant" && a.State != "shelved").DistinctBy(a => a.Device)]).Count > 1, _wait, "an alarm on each of two doors", Ct);
        return (open[0], open[1]);
    }

    private async Task<(HttpClient Client, Guid Id)> UserAsync(HttpClient admin, string login, object[] grants)
    {
        const string Password = "Dev-Watchpoint-1!";
        using var created = await admin.PostAsJsonAsync("api/v1/users", new { login, displayName = login, password = Password }, Ct);
        var body = await created.Content.ReadAsStringAsync(Ct);
        created.IsSuccessStatusCode.ShouldBeTrue(body);
        var id = JsonNode.Parse(body)!["id"]!.GetValue<Guid>();
        using var put = await admin.PutVersionedAsync($"api/v1/users/{id}/grants", 0, new { grants }, Ct);
        put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(Ct));
        using var anonymous = node.Client();
        using var signedIn = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login, password = Password, clientKind = "web", clientInstanceId = login + Guid.NewGuid().ToString("N") }, Ct);
        return (node.Client(JsonNode.Parse(await signedIn.Content.ReadAsStringAsync(Ct))!["accessToken"]!.GetValue<string>()), id);
    }

    [Fact]
    public async Task ALM_I_033_A_file_is_sent_for_an_alarm_and_opened_by_whoever_sees_it()
    {
        using var admin = await AdminAsync();
        var (mine, other) = await OnTwoDoorsAsync(admin);
        object Grant(string permission, params Guid[] devices) => new { permission, scope = new { devices } };
        var (one, two) = (mine.Device!.Value, other.Device!.Value);
        var (sender, _) = await UserAsync(admin, "file-sender", [Grant("alarms.view", one, two), Grant("alarms.comment", one, two)]);
        var (seer, _) = await UserAsync(admin, "file-seer", [Grant("alarms.view", one)]);
        var (stranger, _) = await UserAsync(admin, "file-stranger", [Grant("alarms.view", two), Grant("alarms.comment", two)]);
        using (sender)
        using (seer)
        using (stranger)
        {
            // Sent by who may comment on the alarm, for that alarm.
            (await UploadAsync(seer, mine.Id)).Status.ShouldBe(HttpStatusCode.Forbidden);
            (await UploadAsync(stranger, mine.Id)).Status.ShouldBe(HttpStatusCode.Forbidden);
            (await UploadAsync(sender, null)).Status.ShouldBe(HttpStatusCode.Forbidden);
            var (status, id) = await UploadAsync(sender, mine.Id);
            status.ShouldBe(HttpStatusCode.Created);

            // On another alarm the comment is refused, with the place of the file; on its own the timeline has it.
            using (var wrong = await sender.PostAsJsonAsync($"api/v1/alarms/{other.Id}/comment", new { text = "photo", attachments = new[] { id } }, Ct))
            {
                wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                var body = await wrong.Content.ReadAsStringAsync(Ct);
                body.ShouldContain("/attachments/0");
                body.ShouldContain("alarms.comment.attachment_invalid");
            }

            (await PostAsync(sender, $"api/v1/alarms/{mine.Id}/comment", new { text = "photo", attachments = new[] { id } })).Status.ShouldBe(HttpStatusCode.NoContent);
            await ApiNodeFixture.PollAsync(async () => (await seer.GetStringAsync($"api/v1/alarms/{mine.Id}", Ct)).Contains(id!, StringComparison.Ordinal), _wait, "the file in the timeline", Ct);

            // Opened by who sees the alarm; for everybody else it is not there. Nobody deletes it.
            foreach (var (client, expected) in new[] { (sender, HttpStatusCode.OK), (seer, HttpStatusCode.OK), (stranger, HttpStatusCode.NotFound) })
            {
                using var opened = await client.GetAsync($"api/v1/files/{id}/content", Ct);
                opened.StatusCode.ShouldBe(expected);
            }

            using (var deleted = await sender.DeleteAsync($"api/v1/files/{id}", Ct))
            {
                deleted.IsSuccessStatusCode.ShouldBeFalse();
            }

            // The file of the comment no longer waits for one: twenty more are taken, and not the next.
            for (var i = 0; i < 20; i++)
            {
                (await UploadAsync(sender, mine.Id)).Status.ShouldBe(HttpStatusCode.Created, $"file {i}");
            }

            (await UploadAsync(sender, mine.Id)).Status.ShouldBe(HttpStatusCode.Conflict);
            (await UploadAsync(sender, other.Id)).Status.ShouldBe(HttpStatusCode.Created);
        }
    }

    private static async Task<(HttpStatusCode Status, string? Id)> UploadAsync(HttpClient client, Guid? alarm)
    {
        var png = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        png.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        using var content = new MultipartFormDataContent { { png, "file", "photo.png" } };
        var target = alarm is { } a ? $"&ownerModule=alarms&entityType=alarm&entityId={a}&role=attachment" : string.Empty;
        using var response = await client.PostAsync($"api/v1/files?category=alarm.attachment{target}", content, Ct);
        return (response.StatusCode, response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<JsonNode>(Ct))!["id"]!.GetValue<string>() : null);
    }

    [Fact]
    [Trait("spec", "AUD")]
    public async Task AUD_I_001_An_acknowledged_alarm_and_a_muted_sound_are_in_the_audit_once_with_who_did_it()
    {
        using var admin = await AdminAsync();
        var me = JsonNode.Parse(await admin.GetStringAsync("api/v1/auth/me", Ct))!["user"]!["id"]!.GetValue<string>();
        AlarmDto? alarm = null;
        await ApiNodeFixture.PollAsync(async () => (alarm = (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!
            .FirstOrDefault(a => a.AcknowledgedAt is null && a.State != "shelved")) is not null, _wait, "an alarm nobody has acknowledged", Ct);
        for (var i = 0; i < 2; i++)
        {
            (await SendAsync($"api/v1/alarms/{alarm!.Id}/acknowledge", null, "ack-" + alarm.Id)).ShouldBe(HttpStatusCode.NoContent);
            (await SendAsync("api/v1/alarms/sound/mute", new { durationSeconds = 300 }, "mute-" + alarm.Id)).ShouldBe(HttpStatusCode.NoContent);
        }

        (await SendAsync("api/v1/alarms/sound/mute", new { durationSeconds = 0 }, "none")).ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync("api/v1/alarms/sound/mute", new { durationSeconds = 86_400 }, "day")).ShouldBe(HttpStatusCode.BadRequest);

        var acknowledged = await EntryAsync("alarms.acknowledged", "&objectId=" + alarm.Id);
        acknowledged["correlationId"]!.GetValue<string>().ShouldBe(alarm.Id.ToString());
        acknowledged["actor"]!["id"]!.GetValue<string>().ShouldBe(me);
        var muted = await EntryAsync("alarms.muted", string.Empty);
        muted["actor"]!["id"]!.GetValue<string>().ShouldBe(me);

        async Task<JsonNode> EntryAsync(string action, string filter)
        {
            var (from, to) = (DateTimeOffset.UtcNow.AddHours(-1).ToString("O"), DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
            List<JsonNode?> entries = [];
            await ApiNodeFixture.PollAsync(async () => (entries = [.. JsonNode.Parse(await admin.GetStringAsync(
                $"api/v1/audit?action={action}&from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}{filter}", Ct))!["items"]!.AsArray()]).Count > 0, _wait, action, Ct);
            return entries.ShouldHaveSingleItem()!;
        }

        async Task<HttpStatusCode> SendAsync(string path, object? body, string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", key);
            using var response = await admin.SendAsync(request, Ct);
            return response.StatusCode;
        }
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
