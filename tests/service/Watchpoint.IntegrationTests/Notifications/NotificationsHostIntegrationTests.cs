using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Alarms;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal;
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
[SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "The algorithm of the provider")]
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

    [Fact]
    public async Task NOT_I_017_A_document_has_one_spelling_on_every_way_out_also_when_it_was_stored_in_the_old_one()
    {
        using var admin = node.Client(await node.SignInAsync("desktop", Ct));
        async Task<(JsonNode Body, string Tag)> Send(HttpMethod method, string path, string? json = null, string? tag = null)
        {
            using var request = new HttpRequestMessage(method, "api/v1/" + path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
            if (tag is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", tag);
            }

            using var response = await admin.SendAsync(request, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            response.IsSuccessStatusCode.ShouldBeTrue($"{method} {path}: {body}");
            return (body.Length == 0 ? new JsonObject() : JsonNode.Parse(body)!, response.Headers.ETag?.Tag ?? string.Empty);
        }

        async Task Sql(string sql, Guid id)
        {
            await using var connection = new NpgsqlConnection(node.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", id);
            (await command.ExecuteNonQueryAsync(Ct)).ShouldBeGreaterThan(0);
        }

        // Read on its own, a document names also what is not given.
        static string Given(JsonNode document) => Regex.Replace(document.ToJsonString(), "\"[a-zA-Z]+\":null,?", string.Empty).Replace(",}", "}", StringComparison.Ordinal);

        static string[] Days(JsonNode document) => [.. document["entries"]![0]!["ranges"]![0]!["days"]!.AsArray().Select(d => d!.GetValue<string>())];

        var contact = (await Send(HttpMethod.Post, "notification-contacts", """{"name":"Night guard","email":"nights@site.test","preferredChannels":["email"]}""")).Body["id"]!.GetValue<Guid>();
        var people = $$"""[{"contact":"{{contact}}"}]""";
        var id = (await Send(HttpMethod.Post, "rosters", $$"""
            {"name":"Nights","entries":[{"order":1,"ranges":[{"days":["monday","friday"],"start":"20:00:00","end":"08:00:00"}],"recipients":{{people}}}],"fallback":{{people}}}
            """)).Body["id"]!.GetValue<Guid>();
        var live = (await Send(HttpMethod.Get, "rosters/" + id)).Body;
        Days(live).ShouldBe(["monday", "friday"]);

        // Through a draft that does not touch them: the same documents.
        var (created, tag) = await Send(HttpMethod.Post, "drafts", """{"name":"Nights"}""");
        var draft = "drafts/" + created["id"]!.GetValue<Guid>();
        var inDraft = $"{draft}/objects/notifications.roster/{id}";
        var content = (await Send(HttpMethod.Get, inDraft)).Body["document"]!["content"]!;
        Given(content["entries"]!).ShouldBe(Given(live["entries"]!));
        (await Send(HttpMethod.Get, $"{draft}/objects/notifications.contact/{contact}")).Body["document"]!["content"]!["preferredChannels"]![0]!.GetValue<string>().ShouldBe("email");
        var channel = (await Send(HttpMethod.Get, "notification-channels")).Body["items"]!.AsArray().First(c => c!["document"]!["instanceId"]!.GetValue<string>() == "email-default")!["id"]!.GetValue<Guid>();
        (await Send(HttpMethod.Get, $"{draft}/objects/notifications.channel/{channel}")).Body["document"]!["content"]!["email"]!["security"]!.GetValue<string>().ShouldBe("none");

        // What a client writes in the old spelling comes back in the one spelling, at once and later.
        content["name"] = "Nights of the week";
        string Entry(string days) => $$"""
            {"ref":{"type":"notifications.roster","id":"{{id}}"},"operation":"update","baseVersion":1,"content":{{content.ToJsonString().Replace("monday", days, StringComparison.Ordinal)}}}
            """;
        (var set, tag) = await Send(HttpMethod.Put, draft + "/entries", Entry("Monday"), tag);
        set.ToJsonString().ShouldNotContain("Monday", Case.Sensitive);

        // An open draft, a version and a live document from before.
        await Sql("UPDATE wp_config.draft_entries SET content = replace(replace(content::text, 'monday', 'Monday'), 'friday', 'Friday')::jsonb WHERE object_id = @id", id);
        Days((await Send(HttpMethod.Get, inDraft)).Body["document"]!["content"]!).ShouldBe(["monday", "friday"]);
        var changes = (await Send(HttpMethod.Get, draft + "/diff")).Body["items"]!.AsArray().Single()!.ToJsonString();
        changes.ShouldContain("/name");
        changes.ShouldNotContain("days");

        var version = (await Send(HttpMethod.Post, draft + "/publish", """{"comment":"a name"}""", tag)).Body["version"]!.GetValue<long>();
        live = (await Send(HttpMethod.Get, "rosters/" + id)).Body;
        (live["name"]!.GetValue<string>(), string.Join(',', Days(live))).ShouldBe(("Nights of the week", "monday,friday"));
        await Sql("UPDATE wp_config.version_entries SET after = replace(after::text, 'monday', 'Monday')::jsonb, before = replace(before::text, 'monday', 'Monday')::jsonb WHERE object_id = @id", id);
        Days((await Send(HttpMethod.Get, $"config/versions/{version}/objects/notifications.roster/{id}")).Body).ShouldBe(["monday", "friday"]);
        (await Send(HttpMethod.Get, $"config/versions/{version}")).Body.ToJsonString().ShouldNotContain("Monday", Case.Sensitive);

        // The other tests count what they made themselves.
        await Send(HttpMethod.Delete, "rosters/" + id);
        await Send(HttpMethod.Delete, "notification-contacts/" + contact);
    }

    [Fact]
    public async Task NOT_I_011_Rosters_and_the_subscriptions_of_others_through_the_API()
    {
        using var admin = node.Client(await node.SignInAsync("desktop", Ct));
        async Task<(HttpStatusCode Status, JsonNode? Body)> Send(HttpMethod method, string path, string? json = null, int? version = null)
        {
            using var request = new HttpRequestMessage(method, "api/v1/" + path) { Content = json is null ? null : new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            if (version is { } v)
            {
                request.Headers.TryAddWithoutValidation("If-Match", $"\"{v}\"");
            }

            using var response = await admin.SendAsync(request, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            return (response.StatusCode, body.Length == 0 ? null : JsonNode.Parse(body));
        }

        static string Roster(string fallback) => $$"""
            {"name":"Guards","timeZone":"Europe/Paris","entries":[{"order":1,"ranges":[{"days":["thursday"],"start":"20:00:00","end":"08:00:00"}],"from":"2026-12-01","recipients":[{{fallback}}]}],"fallback":[{{fallback}}]}
            """;
        var (status, contact) = await Send(HttpMethod.Post, "notification-contacts", """{"name":"Guard","email":"guard@site.test"}""");
        status.ShouldBe(HttpStatusCode.Created, contact?.ToJsonString());
        var guard = $$"""{"contact":"{{contact!["id"]!.GetValue<Guid>()}}"}""";

        (await Send(HttpMethod.Post, "rosters", Roster($$"""{"contact":"{{Guid.NewGuid()}}"}"""))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (status, var roster) = await Send(HttpMethod.Post, "rosters", Roster(guard));
        status.ShouldBe(HttpStatusCode.Created, roster?.ToJsonString());
        var path = "rosters/" + roster!["id"]!.GetValue<Guid>();
        (await Send(HttpMethod.Get, "rosters")).Body!["items"]!.AsArray().Count.ShouldBe(1);
        (await Send(HttpMethod.Get, path)).Body!["entries"]![0]!["ranges"]![0]!["days"]![0]!.GetValue<string>().ShouldBe("thursday");

        // Friday 03:00 in Paris belongs to the shift of Thursday.
        var night = (await Send(HttpMethod.Get, path + "/on-duty?at=2026-12-18T02:00:00Z")).Body!;
        (night["onDuty"]![0]!["name"]!.GetValue<string>(), night["usesFallback"]!.GetValue<bool>()).ShouldBe(("Guard", false));
        (await Send(HttpMethod.Get, path + "/on-duty?at=2026-12-18T12:00:00Z")).Body!["usesFallback"]!.GetValue<bool>().ShouldBeTrue();

        var plan = (await Send(HttpMethod.Get, path + "/plan?from=2026-12-17&to=2026-12-18")).Body!;
        plan["timeZone"]!.GetValue<string>().ShouldBe("Europe/Paris");
        plan["days"]!.AsArray().Select(d => $"{d!["date"]!.GetValue<string>()}:" + string.Join(',', d["spans"]!.AsArray().Select(s => s!["usesFallback"]!.GetValue<bool>() ? "-" : s["onDuty"]![0]!["name"]!.GetValue<string>())))
            .ShouldBe(["2026-12-17:-,Guard", "2026-12-18:Guard,-"]);
        (await Send(HttpMethod.Get, path + "/plan?from=2026-12-17&to=2027-03-17")).Status.ShouldBe(HttpStatusCode.BadRequest);

        (await Send(HttpMethod.Put, path, Roster(guard), 7)).Status.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await Send(HttpMethod.Put, path, Roster(guard), 1)).Status.ShouldBe(HttpStatusCode.OK);
        (await Send(HttpMethod.Delete, "notification-contacts/" + contact["id"]!.GetValue<Guid>())).Status.ShouldBe(HttpStatusCode.Conflict);

        // An alarm rule that sends to it keeps it.
        using var parameters = JsonDocument.Parse($$"""{"recipients":[{"roster":"{{roster["id"]!.GetValue<Guid>()}}"}]}""");
        var rule = (await AlarmActionNodeFixture.CreateRuleAsync(admin, new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "roster.used",
            Name = LocalizedName.Of("Calls the guards"),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            Priority = 50,
            Enabled = false,
            Lifecycle = new LifecyclePolicy(),
            Actions = [new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Notify, parameters.RootElement.Clone())],
        }, Ct)).Id.Value;
        (status, var kept) = await Send(HttpMethod.Delete, path);
        (status, kept!["code"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Conflict, "notifications.roster.in_use"), kept.ToJsonString());
        (await Send(HttpMethod.Delete, $"alarm-rules/{rule}")).Status.ShouldBe(HttpStatusCode.NoContent);
        (await Send(HttpMethod.Delete, path)).Status.ShouldBe(HttpStatusCode.NoContent);
        (await Send(HttpMethod.Delete, "notification-contacts/" + contact["id"]!.GetValue<Guid>())).Status.ShouldBe(HttpStatusCode.NoContent);

        (status, var user) = await Send(HttpMethod.Post, "users", """{"login":"roster-ann","displayName":"Ann","password":"Gr4nted-Only-Devices!"}""");
        status.ShouldBe(HttpStatusCode.Created, user?.ToJsonString());
        var subscriptions = $"users/{user!["id"]!.GetValue<Guid>()}/subscriptions";
        (status, var made) = await Send(HttpMethod.Post, subscriptions, """{"kinds":["alarm.raised"]}""");
        status.ShouldBe(HttpStatusCode.Created, made?.ToJsonString());
        (await Send(HttpMethod.Get, subscriptions)).Body!["items"]!.AsArray().Count.ShouldBe(1);
        var one = $"{subscriptions}/{made!["id"]!.GetValue<Guid>()}";
        (await Send(HttpMethod.Put, one, """{"kinds":["alarm.closed"]}""")).Body!["kinds"]![0]!.GetValue<string>().ShouldBe("alarm.closed");
        (await Send(HttpMethod.Delete, one)).Status.ShouldBe(HttpStatusCode.NoContent);
        (await Send(HttpMethod.Get, "me/subscriptions")).Body!["items"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_I_014_An_alarm_by_SMS_with_the_password_from_the_vault_and_the_report_of_the_provider()
    {
        await using var gateway = await SmsGateway.StartAsync(Ct);
        using var admin = node.Client(await node.SignInAsync("desktop", Ct));
        async Task<(HttpStatusCode Status, JsonNode? Body)> Channel(HttpMethod method, string path, SmsSettings settings, Dictionary<string, string>? secrets, long? version = null, string instance = "sms-1")
        {
            using var request = new HttpRequestMessage(method, "api/v1/notification-channels" + path)
            {
                Content = JsonContent.Create(new { document = new ChannelDocument(instance, ChannelKind.Sms, instance == "sms-1", Sms: settings), secrets }, options: AlarmActionNodeFixture.Json),
            };
            if (version is { } v)
            {
                request.Headers.TryAddWithoutValidation("If-Match", $"\"{v}\"");
            }

            using var response = await admin.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            foreach (var value in (secrets ?? []).Values)
            {
                text.ShouldNotContain(value);
            }

            return (response.StatusCode, JsonNode.Parse(text));
        }

        (await Channel(HttpMethod.Post, "", gateway.Settings, null)).Status.ShouldBe(HttpStatusCode.BadRequest, "without its password");
        (await Channel(HttpMethod.Post, "", gateway.Settings, new() { ["/sms/url"] = "x-value" })).Status.ShouldBe(HttpStatusCode.BadRequest);
        var (status, channel) = await Channel(HttpMethod.Post, "", gateway.Settings, new() { ["/sms/secret"] = "key-value", ["/sms/signingSecret"] = "signing-value" });
        status.ShouldBe(HttpStatusCode.Created, channel?.ToJsonString());
        var id = channel!["id"]!.GetValue<Guid>();

        // The password stays with its address: another one does not get it, with it entered again it may.
        var stored = channel["document"]!["sms"]!.Deserialize<SmsSettings>(AlarmActionNodeFixture.Json)!;
        var (moved, why) = await Channel(HttpMethod.Put, "/" + id, stored with { Url = "https://other.example.com/sms?t={{text}}" }, null, channel["version"]!.GetValue<long>());
        moved.ShouldBe(HttpStatusCode.BadRequest);
        why!.ToJsonString().ShouldContain("enter_again");
        (status, channel) = await Channel(HttpMethod.Put, "/" + id, stored with { Short = false, TimeoutSeconds = 20 }, null, channel["version"]!.GetValue<long>());
        status.ShouldBe(HttpStatusCode.OK, "nothing about the address changed: " + channel?.ToJsonString());

        // A modem goes into one channel only.
        var modem = new SmsSettings("modem", Modem: new ModemSettings("server-1", "/dev/ttyUSB0"));
        (await Channel(HttpMethod.Post, "", modem, null, instance: "modem-1")).Status.ShouldBe(HttpStatusCode.Created);
        var (twice, used) = await Channel(HttpMethod.Post, "", modem with { Short = true }, null, instance: "modem-2");
        twice.ShouldBe(HttpStatusCode.BadRequest);
        used!.ToJsonString().ShouldContain("modem_in_use");

        using var parameters = JsonDocument.Parse("""{"channels":["sms"],"recipients":[{"address":{"channel":"sms","value":"+212600000001"}}]}""");
        var rule = await AlarmActionNodeFixture.CreateRuleAsync(admin, new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "it.notify.sms",
            Name = LocalizedName.Of("Door forced (sms)"),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
            Priority = 50,
            Lifecycle = new LifecyclePolicy(),
            Actions = [new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Notify, parameters.RootElement.Clone())],
        }, Ct);
        await ApiNodeFixture.PollAsync(() => Task.FromResult(!gateway.Taken.IsEmpty), _wait, "the SMS reaches the provider", Ct);
        gateway.Taken.TryPeek(out var taken).ShouldBeTrue();
        taken!["key"]!.GetValue<string>().ShouldBe("key-value");
        taken["to"]!.GetValue<string>().ShouldBe("+212600000001");
        taken["text"]!.GetValue<string>().ShouldStartWith("[Critical] Door forced (sms)");
        var message = Guid.Parse(taken["id"]!.GetValue<string>());

        // The same channel becomes one of Twilio, whose report names the message in the address that it signs.
        (status, channel) = await Channel(HttpMethod.Put, "/" + id, new SmsSettings("twilio", "+1", "AC1", CallbackUrl: "https://wp.example.com"), new() { ["/sms/secret"] = "twilio-value" }, channel!["version"]!.GetValue<long>());
        status.ShouldBe(HttpStatusCode.OK, channel?.ToJsonString());
        async Task<HttpStatusCode> Report(string secret)
        {
            var path = $"/api/v1/notifications/callbacks/twilio?instance=sms-1&message={message}";
            using var anonymous = node.Client();
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent([new("MessageStatus", "undelivered"), new("ErrorCode", "30003")]) };
            request.Headers.Add("X-Twilio-Signature", Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("https://wp.example.com" + path + "ErrorCode30003MessageStatusundelivered"))));
            using var response = await anonymous.SendAsync(request, Ct);
            return response.StatusCode;
        }

        async Task<string> MessageAsync() => JsonNode.Parse(await admin.GetStringAsync("api/v1/notifications/messages?channel=Sms", Ct))!["items"]!.AsArray()
            .Single(m => m!["id"]!.GetValue<Guid>() == message)!["status"]!.GetValue<string>();
        await ApiNodeFixture.PollAsync(async () => await MessageAsync() == "sent", _wait, "the message is sent", Ct);
        ((int)await Report("key-value")).ShouldBeInRange(400, 499);
        (await MessageAsync()).ShouldBe("sent");
        (await Report("twilio-value")).ShouldBe(HttpStatusCode.NoContent);
        (await MessageAsync()).ShouldBe("failed");

        (await admin.DeleteAsync($"api/v1/alarm-rules/{rule.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await admin.DeleteAsync("api/v1/notification-channels/" + id, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using var connection = new Npgsql.NpgsqlConnection(node.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var left = new Npgsql.NpgsqlCommand("SELECT count(*) FROM wp_secrets.secrets WHERE name LIKE 'notifications.channel.%'", connection);
        (await left.ExecuteScalarAsync(Ct)).ShouldBe(0L, "the vault keeps no password of a channel that is gone, refused or changed");
    }

    [Fact]
    public async Task NOT_I_008_An_alarm_raised_while_the_messages_cannot_be_stored_is_sent_after_the_node_was_killed()
    {
        using (var admin = node.Client(await node.SignInAsync("desktop", Ct)))
        {
            await ApiNodeFixture.PollAsync(async () => (await AlarmsAsync(admin)).Count > 0, _wait, "the rule works", Ct);
        }

        AlarmDto? alarm = null;
        await using (var connection = new Npgsql.NpgsqlConnection(node.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var hold = new Npgsql.NpgsqlCommand("LOCK TABLE wp_notifications.requests IN ACCESS EXCLUSIVE MODE", connection, transaction))
            {
                await hold.ExecuteNonQueryAsync(Ct);
            }

            var from = DateTimeOffset.UtcNow;
            using var admin = node.Client(await node.SignInAsync("desktop", Ct));
            await ApiNodeFixture.PollAsync(async () =>
            {
                foreach (var open in await AlarmsAsync(admin))
                {
                    if (open.RaisedAt > from)
                    {
                        alarm = open;
                    }
                    else
                    {
                        // Out of the way: a new alarm of the door, not one more occurrence.
                        (await admin.PostAsync($"api/v1/alarms/{open.Id}/acknowledge", null, Ct)).Dispose();
                    }
                }

                return alarm is not null;
            }, _wait, "a new alarm while no message can be stored", Ct);

            // Its record is in the log, its message nowhere.
            await ApiNodeFixture.PollAsync(async () =>
                JsonNode.Parse(await admin.GetStringAsync($"api/v1/alarms/{alarm!.Id}", Ct))!["timeline"]!.AsArray().Any(e => e!["kind"]!.GetValue<string>() == "alarm.raised"),
                _wait, "the alarm is in the log", Ct);
            await node.Host.KillHostOnlyAsync(Ct);
        }

        await node.RestartHostAsync(Ct);
        using var after = node.Client(node.AdminToken);
        JsonArray messages = [];
        await ApiNodeFixture.PollAsync(async () =>
        {
            messages = JsonNode.Parse(await after.GetStringAsync($"api/v1/notifications/messages?alarmId={alarm!.Id}", Ct))!["items"]!.AsArray();
            return messages.Any(m => m!["status"]!.GetValue<string>() == "sent");
        }, _wait, "the message of the alarm is sent by the new process", Ct);
        messages.Count.ShouldBe(1);
    }

    private static async Task<List<AlarmDto>> AlarmsAsync(HttpClient admin) =>
        [.. (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmActionNodeFixture.Json, Ct))!.Where(a => a.RuleKey == NotificationsNodeFixture.Rule)];
}
