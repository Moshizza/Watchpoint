using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Video.Contracts;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>What every endpoint of video asks for (spec VID §11).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class EndpointTests
{
    [Fact]
    public async Task VID_U_031_Every_endpoint_has_its_right()
    {
        var builder = WebApplication.CreateSlimBuilder();
        await using var app = builder.Build();
        app.MapVideoEndpoints();

        ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => string.Join(' ', e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"]) + " " + e.RoutePattern.RawText!.TrimEnd('/')
                + " " + (e.Metadata.GetMetadata<PermissionRequirement>()?.Permission.Value ?? (e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null ? "nothing" : "ticket")))
            .Order(StringComparer.Ordinal).ShouldBe(
            [
                "* /video/v1/ptz ticket",
                "* /video/v1/ws ticket",
                "DELETE /api/v1/video/exports/{export:guid} video.export",
                "GET /api/v1/video/cameras/{id:guid}/capabilities video.live",
                "GET /api/v1/video/cameras/{id:guid}/presets video.ptz",
                "GET /api/v1/video/cameras/{id:guid}/timeline video.playback",
                "GET /api/v1/video/exports video.export",
                "GET /api/v1/video/exports/approvals video.export",
                "GET /api/v1/video/exports/{export:guid} video.export",
                "GET /api/v1/video/gateways admin.health.view",
                "POST /api/v1/video/cameras/{id:guid}/bookmarks video.playback",
                "POST /api/v1/video/cameras/{id:guid}/live video.live",
                "POST /api/v1/video/cameras/{id:guid}/playback video.playback",
                "POST /api/v1/video/cameras/{id:guid}/playback/snapshot video.playback",
                "POST /api/v1/video/cameras/{id:guid}/ptz video.ptz",
                "POST /api/v1/video/cameras/{id:guid}/ptz/ticket video.ptz",
                "POST /api/v1/video/cameras/{id:guid}/snapshot video.live",
                "POST /api/v1/video/exports video.export",
                "POST /api/v1/video/exports/{export:guid}/approve video.export",
                "POST /api/v1/video/exports/{export:guid}/reject video.export",
            ]);
    }

    [Fact]
    public async Task VID_U_032_What_a_camera_can_do_is_what_its_system_says_to_who_may_watch_it()
    {
        await using var node = await VideoHarness.StartAsync();
        var can = (await node.Service.GetCapabilitiesAsync(VideoHarness.Camera, VideoHarness.Alice, VideoHarness.Ct)).Value;
        (can.Live, can.Playback, can.Bookmarks, can.ExportPassword, can.ExportFormats.Single()).ShouldBe((true, true, true, true, "video/mp4"));

        node.Grants.Denied["video.live"] = "common.forbidden";
        (await node.Service.GetCapabilitiesAsync(VideoHarness.Camera, VideoHarness.Alice, VideoHarness.Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        node.Grants.Denied["operate.devices.view"] = "common.forbidden";
        (await node.Service.GetCapabilitiesAsync(VideoHarness.Camera, VideoHarness.Alice, VideoHarness.Ct)).Error.Code.Value.ShouldBe("registry.device.not_found");
    }
}
