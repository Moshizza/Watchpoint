using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationConfigIntegrationTests
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_022_The_editor_reads_the_documents_and_the_script_users_the_caller_may_see()
    {
        await using var node = await StartAsync("aut022", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var viewer = await UserAsync(node, "viewer", administrator: false);
        var nobody = await UserAsync(node, "nobody", administrator: false);
        async Task<HttpClient> ClientAsync(string login, ClientKind kind = ClientKind.Desktop) => new HttpClient { BaseAddress = node.BaseAddress }
            .WithToken(((SignInOutcome.Signed)(await SignInAsync(node, login, kind)).Value).Tokens.AccessToken);

        async Task GrantAsync(UserId user, params string[] permissions) => await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(user, [.. permissions.Select(p =>
            new RightGrant(RightGrantId.New(), user, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        // As the page of the users makes one, by somebody who is no administrator.
        using var http = await ClientAsync("viewer");
        await GrantAsync(viewer, "config.users.edit", "config.rights.edit");
        var made = await http.PostAsJsonAsync("/api/v1/users", new { login = "robot", displayName = "Robot", kind = "script", authSource = "none" }, Ct);
        made.StatusCode.ShouldBe(HttpStatusCode.Created);
        var robot = (await made.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("id").GetGuid();
        var automation = Guid.CreateVersion7();
        await PublishAsync(node, admin, ("automations.automation", automation, EntryOperation.Create,
            $$$"""{"key":"night","name":{"default":"Night"},"enabled":false,"identity":"{{{robot}}}","trigger":{"kind":"manual"},"concurrency":{"policy":"parallel"},"nodes":[{"id":"done","type":"end"}],"edges":[]}"""));

        await GrantAsync(viewer, "config.automations.view");

        // The document comes as it was published, also when it is switched off.
        var listed = (await http.GetFromJsonAsync<JsonElement>("/api/v1/automations/documents", ApiJson.Options, Ct)).EnumerateArray().ShouldHaveSingleItem();
        listed.GetProperty("id").GetGuid().ShouldBe(automation);
        listed.GetProperty("canRun").GetBoolean().ShouldBeTrue();
        var one = await http.GetFromJsonAsync<JsonElement>($"/api/v1/automations/documents/{automation}", ApiJson.Options, Ct);
        one.GetProperty("version").GetInt32().ShouldBe(listed.GetProperty("version").GetInt32());
        one.GetProperty("document").GetProperty("key").GetString().ShouldBe("night");
        one.GetProperty("document").GetProperty("enabled").GetBoolean().ShouldBeFalse();
        (await http.GetAsync($"/api/v1/automations/documents/{Guid.CreateVersion7()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Who may only look needs no list of the script users.
        (await http.GetAsync("/api/v1/automations/identities", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await GrantAsync(viewer, "config.automations.view", "config.automations.edit");
        // "Alarm actions", which the node made for itself, is not among them.
        node.Services.GetRequiredService<IUserDirectory>().FindByLogin(BuiltInUsers.AlarmActions).IsSuccess.ShouldBeTrue();
        var identity = (await http.GetFromJsonAsync<JsonElement>("/api/v1/automations/identities", ApiJson.Options, Ct)).EnumerateArray().ShouldHaveSingleItem();
        identity.GetProperty("id").GetGuid().ShouldBe(robot);
        (identity.GetProperty("name").GetString(), identity.GetProperty("usable").GetBoolean()).ShouldBe(("Robot", true));

        // Nobody else: neither without a sign-in, nor without the right.
        using var stranger = new HttpClient { BaseAddress = node.BaseAddress };
        using var other = await ClientAsync("nobody");
        foreach (var path in new[] { "documents", $"documents/{automation}", "identities" })
        {
            (await stranger.GetAsync($"/api/v1/automations/{path}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await other.GetAsync($"/api/v1/automations/{path}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
    }
}
