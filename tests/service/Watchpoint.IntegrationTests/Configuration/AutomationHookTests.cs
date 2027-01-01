using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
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
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationConfigIntegrationTests
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_020_Another_system_starts_an_automation_with_a_signed_request()
    {
        await using var node = await StartAsync("aut020", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var editor = await UserAsync(node, "editor", administrator: false);
        var (robot, automation) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"caller","displayName":"Caller","kind":"script","authSource":"none"}"""));
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(editor, [.. new[] { "config.automations.view", "config.automations.edit", AutomationPermissions.View, AutomationPermissions.Run }.Select(p =>
            new RightGrant(RightGrantId.New(), editor, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        var document = $$$"""
            {"key":"from-outside","name":{"default":"From outside"},"identity":"{{{robot}}}","trigger":{"kind":"webhook","parameters":[{"name":"door","type":"string","required":true}]},
             "concurrency":{"policy":"parallel"},"nodes":[{"id":"ask","type":"if","condition":"trigger.parameters.door == 'north'"},
             {"id":"north","type":"end","message":"{{trigger.request}} north"},{"id":"other","type":"end","message":"{{trigger.request}} other"}],
             "edges":[{"from":"ask","to":"north","branch":"then"},{"from":"ask","to":"other","branch":"else"}]}
            """;
        await PublishAsync(node, admin, ("automations.automation", automation, EntryOperation.Create, document));

        var tokens = ((SignInOutcome.Signed)(await SignInAsync(node, "editor", ClientKind.Desktop)).Value).Tokens;
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(tokens.AccessToken);
        using var outside = new HttpClient { BaseAddress = node.BaseAddress };

        // As everything that changes the configuration, only on the desktop.
        using (var web = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, "editor")).Value).Tokens.AccessToken))
        {
            var elsewhere = await web.PostAsJsonAsync($"/api/v1/automations/{automation}/hook-secret", new { }, ApiJson.Options, Ct);
            (await elsewhere.Content.ReadAsStringAsync(Ct)).ShouldContain("api.client_kind.not_allowed");
        }

        // The secret is shown to who proves again who they are, once.
        var unproven = await http.PostAsJsonAsync($"/api/v1/automations/{automation}/hook-secret", new { }, ApiJson.Options, Ct);
        unproven.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await unproven.Content.ReadAsStringAsync(Ct));
        var proof = (await node.Services.GetRequiredService<IAuthenticationService>().StepUpAsync(tokens.Session, new StepUpRequest(UserPassword), Ct)).Value.StepUpToken;
        var made = await http.PostAsJsonAsync($"/api/v1/automations/{automation}/hook-secret", new { stepUpToken = proof }, ApiJson.Options, Ct);
        made.StatusCode.ShouldBe(HttpStatusCode.OK, await made.Content.ReadAsStringAsync(Ct));
        var hook = await made.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct);
        var (path, secret) = (hook.GetProperty("path").GetString()!, hook.GetProperty("secret").GetString()!);

        async Task<HttpResponseMessage> SendAsync(string to, string key, string id, string body)
        {
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var mac = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{t}.{id}.{body}")));
            using var request = new HttpRequestMessage(HttpMethod.Post, to) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Watchpoint-Signature", $"t={t},id={id},v1={mac}");
            return await outside.SendAsync(request, Ct);
        }

        // Whoever cannot sign learns nothing, not even whether there is an automation.
        const string body = """{"door":"north","other":1}""";
        var wrong = await SendAsync(path, "wrong", "event-1", body);
        var nothing = await SendAsync($"/api/v1/automations/hooks/{Guid.CreateVersion7()}", secret, "event-1", body);
        (wrong.StatusCode, nothing.StatusCode).ShouldBe((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized));
        async Task<string> CodeAsync(HttpResponseMessage answer) => (await answer.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("code").GetString()!;
        (await CodeAsync(wrong), await CodeAsync(nothing)).ShouldBe(("common.unauthenticated", "common.unauthenticated"));

        // The same event twice is one run.
        (await SendAsync(path, secret, "event-1", body)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await SendAsync(path, secret, "event-1", body)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await SendAsync(path, secret, "event-2", body)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        async Task<List<(string Status, string Text)>> RunsAsync() => [.. (await http.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs?automation={automation}", ApiJson.Options, Ct)).GetProperty("items").EnumerateArray()
            .Select(r => (r.GetProperty("status").GetString()!, r.GetProperty("trigger").GetString() + " " + r.GetProperty("message").GetString())).OrderBy(r => r.Item2, StringComparer.Ordinal)];

        // They run side by side, so either can be the first to end.
        await Eventually.UntilAsync(async () => (await RunsAsync()).Count(r => r.Status is not ("requested" or "queued" or "running")) >= 2, TimeSpan.FromSeconds(30), "both ran", ct: Ct);
        (await RunsAsync()).ShouldBe([("succeeded", "webhook event-1 north"), ("succeeded", "webhook event-2 north")]);

        // Last: the server closes the connection of a body it does not read.
        (await SendAsync(path, secret, "large", $$"""{"door":"{{new string('x', 70_000)}}"}""")).StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }
}
