using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Testing.Http;
using Xunit;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>The steps of an automation with cameras (spec AUT §7.9), on a node with cameras.</summary>
public sealed partial class VideoGatewayTests
{
    private static readonly string[] _filmRights = ["operate.devices.view", "video.live", "video.playback", "automations.showOnScreens"];

    [Fact]
    public async Task AUT_I_027_A_run_takes_a_picture_and_shows_a_camera_to_those_who_may_see_it()
    {
        using var admin = node.Client(node.AdminToken);
        var camera = await CameraWithAsync(admin, "playback");
        var (watcherId, watcher) = await UserAsync(admin, "operate.devices.view", "video.live", "automations.view", "automations.run");
        var (blindId, blind) = await UserAsync(admin, "operate.devices.view", "automations.view");
        var (_, stranger) = await UserAsync(admin, "operate.devices.view", "video.live", "automations.view");
        using var first = watcher;
        using var second = blind;
        using var third = stranger;
        var (robot, flow) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(admin, "identity.user", robot, """{"login":"film-robot","displayName":"Film robot","kind":"script","authSource":"none"}""");
        using (var put = await admin.PutVersionedAsync($"api/v1/users/{robot}/grants", 0, new { grants = _filmRights.Select(Grant).ToArray() }, Ct))
        {
            put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(Ct));
        }

        await PublishAsync(admin, "automations.automation", flow, $$$"""
            {"key":"film","name":{"default":"Film it"},"identity":"{{{robot}}}","trigger":{"kind":"manual"},"concurrency":{"policy":"parallel"},
             "nodes":[{"id":"shot","type":"snapshot","cameras":["{{{camera}}}"]},
               {"id":"show","type":"showOnScreens","cameras":["{{{camera}}}"],"text":"Look here","to":{"users":["{{{watcherId}}}","{{{blindId}}}"]},"duration":"PT10M"},
               {"id":"mark","type":"bookmark","cameras":["{{{camera}}}"],"text":"Filmed"},
               {"id":"end","type":"end","message":"{{steps.shot.taken}} {{steps.show.reached}} {{steps.mark.marked}}"}],
             "edges":[{"from":"shot","to":"show"},{"from":"show","to":"mark"},{"from":"mark","to":"end"}]}
            """);
        using var started = await watcher.PostAsJsonAsync($"api/v1/automations/{flow}/start", new { }, Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Ct));
        var run = JsonNode.Parse(await started.Content.ReadAsStringAsync(Ct))!["run"]!.GetValue<Guid>();
        async Task<JsonNode> DetailAsync(HttpClient who) => JsonNode.Parse(await who.GetStringAsync($"api/v1/automation-runs/{run}", Ct))!;
        JsonNode detail = new JsonObject();
        await ApiNodeFixture.PollAsync(async () => (detail = await DetailAsync(watcher))["run"]!["status"]!.GetValue<string>() is not ("requested" or "queued" or "running"), TimeSpan.FromSeconds(60), "the run ends", Ct);
        detail["run"]!["status"]!.GetValue<string>().ShouldBe("succeeded", detail.ToJsonString());
        detail["run"]!["message"]!.GetValue<string>().ShouldBe("1 2 1");

        // The picture: for whoever may see the camera.
        static JsonNode Step(JsonNode of, string id) => of["steps"]!.AsArray().Single(s => s!["step"]!.GetValue<string>() == id)!;
        var picture = Step(detail, "shot")["pictures"]!.AsArray().ShouldHaveSingleItem()!;
        picture["cameraId"]!.GetValue<Guid>().ShouldBe(camera);
        Step(await DetailAsync(blind), "shot")["pictures"]!.AsArray().ShouldBeEmpty();
        var file = new Uri($"api/v1/files/{picture["fileId"]!.GetValue<Guid>()}/content", UriKind.Relative);
        (await StatusAsync(watcher, file), await StatusAsync(blind, file)).ShouldBe((HttpStatusCode.OK, HttpStatusCode.NotFound));

        // What is shown: with the cameras each may see, and to nobody else.
        var screen = new Uri($"api/v1/automation-screens/{run}/{Step(detail, "show")["number"]!.GetValue<int>()}", UriKind.Relative);
        var seen = JsonNode.Parse(await watcher.GetStringAsync(screen, Ct))!;
        (seen["text"]!.GetValue<string>(), seen["cameras"]!.AsArray().Single()!["id"]!.GetValue<Guid>(), seen["hidden"]!.GetValue<int>()).ShouldBe(("Look here", camera, 0));
        var hidden = JsonNode.Parse(await blind.GetStringAsync(screen, Ct))!;
        (hidden["cameras"]!.AsArray().Count, hidden["hidden"]!.GetValue<int>()).ShouldBe((0, 1));
        hidden.ToJsonString().ShouldNotContain(camera.ToString());
        (await StatusAsync(stranger, screen)).ShouldBe(HttpStatusCode.NotFound);
        using var anonymous = node.Client();
        (await StatusAsync(anonymous, screen)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient who, Uri url)
    {
        using var response = await who.GetAsync(url, Ct);
        return response.StatusCode;
    }

    private static async Task PublishAsync(HttpClient admin, string type, Guid id, string content)
    {
        using var created = await admin.PostAsJsonAsync("api/v1/drafts", new { name = type }, Ct);
        var draft = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<Guid>();
        var tag = await SendAsync(HttpMethod.Put, "entries", created.Headers.ETag!.Tag, new { @ref = new { type, id }, operation = "create", content = JsonNode.Parse(content) });
        await SendAsync(HttpMethod.Post, "publish", tag, new { comment = "for a test" });

        async Task<string> SendAsync(HttpMethod method, string what, string etag, object body)
        {
            using var request = new HttpRequestMessage(method, new Uri($"api/v1/drafts/{draft}/{what}", UriKind.Relative)) { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("If-Match", etag);
            using var response = await admin.SendAsync(request, Ct);
            response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync(Ct));
            return response.Headers.ETag?.Tag ?? string.Empty;
        }
    }
}
