using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scheduling;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>
/// The configuration REST API on a composed node (spec CFG §6.1, §7.3; CFG-I-009, T3.02d): registry and configuration modules on
/// PostgreSQL, the API pipeline with desktop tokens; a draft is edited, published and rolled back over HTTP only.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "CFG")]
public sealed class ConfigurationApiIntegrationTests(PostgresContainerFixture postgres)
{
    private static readonly UserId _alice = UserId.From(Guid.Parse("0a000000-0000-0000-0000-00000000a11c"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_I_009_Draft_edited_published_and_rolled_back_over_HTTP()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "cfg-i009", new NodeOptions(
            [new ConfigurationModule()], new Dictionary<string, string?>(), services =>
            {
                services.TryAddSingleton<IConfigurationAuthorizer, AllowAll>();
                services.AddSingleton<IUserNames, OnlyAlice>(); // from the module IDN on a real node
                services.AddScheduling();
            }, null), Ct);
        node.Services.GetServices<ILiveTopic>().Select(t => t.Name).ShouldContain("drafts");
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(TestApi.UserToken(_alice, administrator: false));

        var created = await http.PostAsJsonAsync("/api/v1/drafts", new { name = "Lobby" }, ApiJson.Options, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var draft = (await created.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("id").GetGuid();
        var version = Tag(created);

        var lobby = Guid.CreateVersion7();
        var entry = new
        {
            @ref = new { type = "registry.location", id = lobby },
            operation = "create",
            content = new { name = new { @default = "Lobby" }, kind = "zone", parentId = node.Root.Value },
        };
        var set = await SendAsync(http, HttpMethod.Put, $"/api/v1/drafts/{draft}/entries", version, entry);
        set.StatusCode.ShouldBe(HttpStatusCode.OK, await set.Content.ReadAsStringAsync(Ct));
        version = Tag(set);

        var diff = await http.GetFromJsonAsync<JsonElement>($"/api/v1/drafts/{draft}/diff", ApiJson.Options, Ct);
        diff.GetProperty("items")[0].GetProperty("operation").GetString().ShouldBe("create");

        var published = await SendAsync(http, HttpMethod.Post, $"/api/v1/drafts/{draft}/publish", version, new { comment = "over HTTP" });
        published.StatusCode.ShouldBe(HttpStatusCode.OK, await published.Content.ReadAsStringAsync(Ct));
        var number = (await published.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("version").GetInt64();
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeTrue();
        (await node.ScalarAsync<string>("SELECT comment FROM wp_config.versions WHERE version = @v", Ct, ("v", number))).ShouldBe("over HTTP");

        var versions = await http.GetFromJsonAsync<JsonElement>("/api/v1/config/versions", ApiJson.Options, Ct);
        versions.GetProperty("items")[0].GetProperty("version").GetInt64().ShouldBe(number);
        versions.GetProperty("items")[0].GetProperty("authorName").GetString().ShouldBe("Alice");
        var held = await http.PostAsync(new Uri($"/api/v1/config/locks/registry.location/{lobby}", UriKind.Relative), null, Ct);
        held.StatusCode.ShouldBe(HttpStatusCode.OK, await held.Content.ReadAsStringAsync(Ct));
        (await held.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("userName").GetString().ShouldBe("Alice");

        var undo = await http.PostAsJsonAsync($"/api/v1/config/versions/{number}/rollback", new { }, ApiJson.Options, Ct);
        undo.StatusCode.ShouldBe(HttpStatusCode.Created);
        var undoDraft = (await undo.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("id").GetGuid();
        var undone = await SendAsync(http, HttpMethod.Post, $"/api/v1/drafts/{undoDraft}/publish", Tag(undo), new { comment = "undo" });
        undone.StatusCode.ShouldBe(HttpStatusCode.OK, await undone.Content.ReadAsStringAsync(Ct));
        node.Registry.GetLocation(LocationId.From(lobby)).IsSuccess.ShouldBeFalse();
        (await node.ScalarAsync<long>("SELECT COUNT(*) FROM wp_config.versions", Ct)).ShouldBe(2);
    }

    private static long Tag(HttpResponseMessage response) => ApiRequest.ParseETag(response.Headers.ETag?.Tag) ?? throw new InvalidOperationException("no ETag");

    private static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string url, long version, object body)
    {
        var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, ApiJson.Options), Encoding.UTF8, "application/json"),
        };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue("\"" + version.ToString(CultureInfo.InvariantCulture) + "\""));
        return http.SendAsync(request, Ct);
    }

    private sealed class OnlyAlice : IUserNames
    {
        public string? NameOf(UserId? user) => user == _alice ? "Alice" : null;
    }

    private sealed class AllowAll : IConfigurationAuthorizer
    {
        public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) => ValueTask.FromResult(true);
    }
}
