using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Http;
using Xunit;

namespace Watchpoint.IntegrationTests.Audit;

/// <summary>What people do through the API to sessions, passwords, accounts and rights is in the audit, each once, with who did it and without secrets (spec AUD §4.1, issue #1033).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "AUD")]
public sealed class AuditedAccountsTests(ApiNodeFixture node) : IClassFixture<ApiNodeFixture>
{
    private const string Password = "Dev-Watchpoint-1!";
    private const string NewPassword = "Other-Watchpoint-2!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Admin() => node.Client(node.AdminToken);

    [Fact]
    public async Task AUD_I_009_Signing_out_is_in_the_audit_once()
    {
        using var admin = Admin();
        var person = await PersonAsync(node, admin, "signs-out");
        using var client = node.Client(person.AccessToken);

        (await SendAsync(client, HttpMethod.Post, "api/v1/auth/sign-out")).ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(client, HttpMethod.Post, "api/v1/auth/sign-out")).ShouldBe(HttpStatusCode.Unauthorized);

        var entry = await OnlyAsync(admin, "identity.signedOut", person.Id);
        ShouldBe(entry, "success", "normal", person.Id);
        entry["details"]!["sessionId"]!.GetValue<string>().ShouldBe(person.Session);
        entry["details"]!["clientKind"]!.GetValue<string>().ShouldBe("Desktop");
        entry["details"]!["remoteIp"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
        (await EntriesAsync(admin, "identity.sessionRevoked", person.Id)).ShouldBeEmpty("one fact, one entry");
    }

    [Fact]
    public async Task AUD_I_010_A_session_ended_by_an_administrator_is_no_sign_out()
    {
        using var admin = Admin();
        var person = await PersonAsync(node, admin, "is-signed-out");

        (await SendAsync(admin, HttpMethod.Delete, $"api/v1/sessions/{person.Session}?reason=left")).ShouldBe(HttpStatusCode.NoContent);

        ShouldBe(await OnlyAsync(admin, "identity.sessionRevoked", person.Id), "success", "sensitive", await MeAsync(admin));
        (await EntriesAsync(admin, "identity.signedOut", person.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUD_I_011_A_changed_password_is_in_the_audit_whoever_changed_it()
    {
        using var admin = Admin();
        var own = await PersonAsync(node, admin, "changes-own");
        using (var client = node.Client(own.AccessToken))
        {
            (await SendAsync(client, HttpMethod.Post, "api/v1/auth/change-password", new { current = Password, @new = NewPassword })).ShouldBe(HttpStatusCode.NoContent);
        }

        var changed = await OnlyAsync(admin, "identity.passwordChanged", own.Id);
        ShouldBe(changed, "success", "normal", own.Id);
        changed["details"]!["forced"]!.GetValue<string>().ShouldBe("false");

        // By an administrator, who wants the person to choose another one; then the person does.
        var reset = await PersonAsync(node, admin, "is-reset");
        (await SendAsync(admin, HttpMethod.Post, $"api/v1/users/{reset.Id}/password", new { password = NewPassword, mustChange = true })).ShouldBe(HttpStatusCode.NoContent);
        ShouldBe(await OnlyAsync(admin, "identity.passwordReset", reset.Id), "success", "sensitive", await MeAsync(admin));
        (await EntriesAsync(admin, "identity.passwordChanged", reset.Id)).ShouldBeEmpty("the administrator's act is the reset");

        var step = await SignInAsync(node, "is-reset", NewPassword);
        using (var anonymous = node.Client())
        {
            (await SendAsync(anonymous, HttpMethod.Post, "api/v1/auth/change-password",
                new { @new = "Third-Watchpoint-3!", changeToken = step["changeToken"]!.GetValue<string>() })).ShouldBe(HttpStatusCode.OK);
        }

        var forced = await OnlyAsync(admin, "identity.passwordChanged", reset.Id);
        ShouldBe(forced, "success", "normal", reset.Id);
        forced["details"]!["forced"]!.GetValue<string>().ShouldBe("true");
        (await EntriesAsync(admin, "identity.passwordReset", reset.Id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AUD_I_012_A_renewal_token_used_again_is_in_the_audit_once_without_the_token()
    {
        using var admin = Admin();
        var person = await PersonAsync(node, admin, "token-reused");
        using var anonymous = node.Client();
        async Task<HttpStatusCode> RefreshAsync(string client) => await SendAsync(anonymous, HttpMethod.Post, "api/v1/auth/refresh",
            new { refreshToken = person.RefreshToken, clientKind = "desktop", clientInstanceId = client });
        (await RefreshAsync(person.Instance)).ShouldBe(HttpStatusCode.OK);

        (await RefreshAsync("somebody-else")).ShouldBe(HttpStatusCode.Unauthorized);
        (await RefreshAsync("somebody-else")).ShouldBe(HttpStatusCode.Unauthorized);

        var entry = await OnlyAsync(admin, "identity.tokenTheftDetected", person.Id);
        ShouldBe(entry, "failure", "sensitive", null);
        entry["details"]!["sessionId"]!.GetValue<string>().ShouldBe(person.Session);
        entry.ToJsonString().ShouldNotContain(person.RefreshToken);
    }

    [Fact]
    public async Task AUD_I_013_An_attempt_to_give_more_rights_than_one_has_is_in_the_audit_as_denied()
    {
        using var admin = Admin();
        var giver = await PersonAsync(node, admin, "gives-too-much", "config.rights.edit", "config.rights.view");
        var target = await PersonAsync(node, admin, "gets-too-much");
        using var client = node.Client(giver.AccessToken);

        using var refused = await client.PutVersionedAsync($"api/v1/users/{target.Id}/grants", 0, Grants("admin.audit.view"), Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync(Ct));

        var entry = await OnlyAsync(admin, "rights.escalationDenied", target.Id);
        ShouldBe(entry, "denied", "sensitive", giver.Id);
        entry["details"]!["permission"]!.GetValue<string>().ShouldBe("admin.audit.view");
        entry["details"]!["reason"]!.GetValue<string>().ShouldBe("permission_not_held");

        // One's own rights.
        var version = JsonNode.Parse(await client.GetStringAsync($"api/v1/users/{giver.Id}/grants", Ct))!["version"]!.GetValue<long>();
        using var self = await client.PutVersionedAsync($"api/v1/users/{giver.Id}/grants", version, Grants("config.rights.edit", "config.rights.view", "admin.audit.view"), Ct);
        self.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await OnlyAsync(admin, "rights.escalationDenied", giver.Id))["details"]!["reason"]!.GetValue<string>().ShouldBe("self_change");
    }

    [Fact]
    public async Task AUD_I_014_Who_makes_changes_and_deletes_a_user_is_in_the_audit_without_the_values_of_the_person()
    {
        using var admin = Admin();
        var me = await MeAsync(admin);
        var person = await PersonAsync(node, admin, "has-an-account");
        var created = await OnlyAsync(admin, "identity.userCreated", person.Id);
        ShouldBe(created, "success", "sensitive", me);
        created["actor"]!["client"]!.GetValue<string>().ShouldBe("desktop", StringCompareShould.IgnoreCase);
        created["actor"]!["ipAddress"]!.GetValue<string>().ShouldNotBeNullOrEmpty();

        // A list of fields; what an account may do with its value, the rest without.
        (await PatchAsync(admin, $"api/v1/users/{person.Id}", new { displayName = "Ann Example", email = "ann@example.invalid" })).ShouldBe(HttpStatusCode.OK);
        (await PatchAsync(admin, $"api/v1/users/{person.Id}", new { displayName = "Ann Example" })).ShouldBe(HttpStatusCode.OK);
        (await PatchAsync(admin, $"api/v1/users/{person.Id}", new { enabled = false })).ShouldBe(HttpStatusCode.OK);
        var updates = await EntriesAsync(admin, "identity.userUpdated", person.Id, 2);
        updates.Select(u => u["details"]!["fields"]!.GetValue<string>()).ShouldBe(["displayName,email", "enabled"], ignoreOrder: true, "what changes nothing is no entry");
        ShouldBe(updates.Single(u => u["details"]!["fields"]!.GetValue<string>() == "displayName,email"), "success", "normal", me);
        var disabled = updates.Single(u => u["details"]!["fields"]!.GetValue<string>() == "enabled");
        ShouldBe(disabled, "success", "sensitive", me);
        disabled["details"]!["enabled"]!.GetValue<string>().ShouldBe("false");

        (await SendAsync(admin, HttpMethod.Delete, $"api/v1/users/{person.Id}")).ShouldBe(HttpStatusCode.NoContent);
        ShouldBe(await OnlyAsync(admin, "identity.userDeleted", person.Id), "success", "sensitive", me);

        // The entry keeps the id only; the name beside it is looked up for who reads.
        string.Concat(updates.Append(created).Select(e => e["details"]!.ToJsonString())).ShouldNotContain("ann", Case.Insensitive);
    }

    [Fact]
    public async Task AUD_I_015_Changed_grants_are_in_the_audit_with_the_permission_and_the_place()
    {
        using var admin = Admin();
        var me = await MeAsync(admin);
        var person = await PersonAsync(node, admin, "has-grants", "operate.events.view", "config.users.view");
        ShouldBe(await OnlyAsync(admin, "rights.grantsChanged", person.Id), "success", "sensitive", me);

        var path = $"api/v1/users/{person.Id}/grants";
        var version = JsonNode.Parse(await admin.GetStringAsync(path, Ct))!["version"]!.GetValue<long>();
        using (var put = await admin.PutVersionedAsync(path, version, Grants("config.users.view", "config.rights.view"), Ct))
        {
            put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(Ct));
            version = JsonNode.Parse(await put.Content.ReadAsStringAsync(Ct))!["version"]!.GetValue<long>();
        }

        // The same again changes nothing.
        using (var same = await admin.PutVersionedAsync(path, version, Grants("config.users.view", "config.rights.view"), Ct))
        {
            same.IsSuccessStatusCode.ShouldBeTrue(await same.Content.ReadAsStringAsync(Ct));
        }

        var entries = await EntriesAsync(admin, "rights.grantsChanged", person.Id, 2);
        entries.Count.ShouldBe(2);
        var changed = entries.Single(e => e["details"]!["removedCount"]!.GetValue<int>() == 1)["details"]!;
        changed["added"]!.AsArray().ShouldHaveSingleItem()!["permission"]!.GetValue<string>().ShouldBe("config.rights.view");
        changed["removed"]!.AsArray().ShouldHaveSingleItem()!["permission"]!.GetValue<string>().ShouldBe("operate.events.view");
        changed["added"]![0]!["scope"]!["everything"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task AUD_I_016_Who_makes_changes_and_deletes_a_user_group_is_in_the_audit_with_who_joined_and_left()
    {
        using var admin = Admin();
        var me = await MeAsync(admin);
        var (first, second) = (await PersonAsync(node, admin, "first-member"), await PersonAsync(node, admin, "second-member"));
        using var made = await admin.PostAsJsonAsync("api/v1/user-groups", new { name = "Night shift", members = new[] { first.Id } }, Ct);
        var body = await made.Content.ReadAsStringAsync(Ct);
        made.StatusCode.ShouldBe(HttpStatusCode.Created, body);
        var id = JsonNode.Parse(body)!["id"]!.GetValue<string>();
        (await PatchAsync(admin, $"api/v1/user-groups/{id}", new { members = new[] { second.Id } })).ShouldBe(HttpStatusCode.OK);
        (await SendAsync(admin, HttpMethod.Delete, $"api/v1/user-groups/{id}")).ShouldBe(HttpStatusCode.NoContent);

        var entries = await EntriesAsync(admin, "rights.groupChanged", id, 3);
        entries.Select(e => e["details"]!["change"]!.GetValue<string>()).ShouldBe(["created", "updated", "deleted"], ignoreOrder: true);
        foreach (var entry in entries)
        {
            ShouldBe(entry, "success", "sensitive", me);
        }

        var updated = entries.Single(e => e["details"]!["change"]!.GetValue<string>() == "updated")["details"]!;
        updated["membersAdded"]!.AsArray().ShouldHaveSingleItem()!.GetValue<string>().ShouldBe(second.Id);
        updated["membersRemoved"]!.AsArray().ShouldHaveSingleItem()!.GetValue<string>().ShouldBe(first.Id);
    }

    private static async Task<HttpStatusCode> PatchAsync(HttpClient client, string path, object body)
    {
        var version = JsonNode.Parse(await client.GetStringAsync(path, Ct))!["version"]!.GetValue<long>();
        using var request = new HttpRequestMessage(HttpMethod.Patch, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    internal static object Grants(params string[] permissions) => new { grants = permissions.Select(p => new { permission = p, scope = new { everything = true } }) };

    internal static string Iso(DateTimeOffset at) => Uri.EscapeDataString(at.ToString("O", CultureInfo.InvariantCulture));

    internal static async Task<HttpStatusCode> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    internal static async Task<string> MeAsync(HttpClient client) =>
        JsonNode.Parse(await client.GetStringAsync("api/v1/auth/me", Ct))!["user"]!["id"]!.GetValue<string>();

    internal sealed record Person(string Id, string AccessToken, string RefreshToken, string Session, string Instance);

    internal static async Task<Person> PersonAsync(ApiNodeFixture node, HttpClient admin, string login, params string[] permissions)
    {
        using var created = await admin.PostAsJsonAsync("api/v1/users", new { login, displayName = login, password = Password }, Ct);
        var body = await created.Content.ReadAsStringAsync(Ct);
        created.IsSuccessStatusCode.ShouldBeTrue(body);
        var id = JsonNode.Parse(body)!["id"]!.GetValue<string>();
        if (permissions.Length > 0)
        {
            using var put = await admin.PutVersionedAsync($"api/v1/users/{id}/grants", 0, Grants(permissions), Ct);
            put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(Ct));
        }

        var tokens = await SignInAsync(node, login, Password);
        return new Person(id, tokens["accessToken"]!.GetValue<string>(), tokens["refreshToken"]!.GetValue<string>(), tokens["sessionId"]!.GetValue<string>(), "audit-" + login);
    }

    internal static async Task<JsonNode> SignInAsync(ApiNodeFixture node, string login, string password, string clientKind = "desktop")
    {
        using var anonymous = node.Client();
        using var response = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in", new { login, password, clientKind, clientInstanceId = "audit-" + login }, Ct);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
    }

    internal static void ShouldBe(JsonNode entry, string outcome, string severity, string? actor)
    {
        entry["outcome"]!.GetValue<string>().ShouldBe(outcome);
        entry["severity"]!.GetValue<string>().ShouldBe(severity);
        entry["actor"]!["id"]?.GetValue<string>().ShouldBe(actor);
        (entry["actor"]!["id"] is null).ShouldBe(actor is null);
        foreach (var secret in new[] { Password, NewPassword, "Third-Watchpoint-3!" })
        {
            entry.ToJsonString().ShouldNotContain(secret);
        }
    }

    internal static async Task<JsonNode> OnlyAsync(HttpClient admin, string action, string about) => (await EntriesAsync(admin, action, about, 1)).ShouldHaveSingleItem();

    /// <summary>The entries of an action, when there are as many as expected and everything done before is stored.</summary>
    internal static async Task<List<JsonNode>> EntriesAsync(HttpClient admin, string action, string? about, int atLeast = 0)
    {
        // One writer stores in order: what was done before this export is in the trail when the export is. Its start tells it from others.
        var from = DateTimeOffset.UtcNow.AddHours(-1);
        var range = $"from={Iso(from)}&to={Iso(from.AddHours(2))}";
        using (await admin.GetAsync($"api/v1/audit/export?format=csv&{range}&action=audit.none", Ct))
        {
        }

        List<JsonNode> found = [];
        await ApiNodeFixture.PollAsync(async () =>
        {
            var exports = JsonNode.Parse(await admin.GetStringAsync($"api/v1/audit?action=audit.exported&limit=100&{range}", Ct))!["items"]!.AsArray();
            var filter = about is null ? string.Empty : "&objectId=" + about;
            found = [.. JsonNode.Parse(await admin.GetStringAsync($"api/v1/audit?action={action}{filter}&limit=100&{range}", Ct))!["items"]!.AsArray().Select(e => e!)];
            return exports.Any(e => e!["details"]!["from"]!.GetValue<DateTimeOffset>() == from) && found.Count >= atLeast;
        }, TestTimeouts.Container, $"at least {atLeast} {action} about {about ?? "anything"}", Ct);
        return found;
    }
}
