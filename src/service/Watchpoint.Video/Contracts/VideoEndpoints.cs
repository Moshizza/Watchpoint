using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Internal;
using Watchpoint.Video.Internal.Exports;
using Watchpoint.Video.Internal.Proxy;
using Watchpoint.Video.Internal.Ptz;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Contracts;

/// <summary>The endpoints of video (spec VID §11).</summary>
public static class VideoEndpoints
{
    /// <summary>Maps <c>/api/v1/video</c> and <c>/video/v1/ws</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The route builder.</returns>
    public static IEndpointRouteBuilder MapVideoEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var cameras = endpoints.MapGroup("/api/v1/video/cameras/{id:guid}").WithTags("Video").RequirePermission("video.live");
        cameras.MapGet("/capabilities", CapabilitiesAsync).OperationRead().Produces<VideoCapabilitiesDto>().WithName("Video_GetCapabilities").WithSummary("What a camera can do");
        cameras.MapPost("/live", LiveAsync).OperationRead().Produces<StreamTicketDto>().WithName("Video_RequestLive").WithSummary("A ticket for the live video of a camera: good once, for 30 s, on this node");

        // Not among the operation reads: it writes.
        endpoints.MapGroup("/api/v1/video/cameras/{id:guid}").WithTags("Video").RequirePermission("video.live")
            .MapPost("/snapshot", PictureAsync).Produces<PictureDto>().WithName("Video_TakeSnapshot").WithSummary("Stores a picture of a camera as it is now");

        var recordings = endpoints.MapGroup("/api/v1/video/cameras/{id:guid}").WithTags("Video").RequirePermission("video.playback");
        recordings.MapPost("/playback", PlaybackAsync).Produces<StreamTicketDto>().WithName("Video_RequestPlayback").WithSummary("A ticket for a recording of a camera: good once, for 30 s, on this node");
        recordings.MapPost("/playback/snapshot", RecordedPictureAsync).Produces<PictureDto>().WithName("Video_TakeRecordedSnapshot").WithSummary("Stores a picture of the recording of a camera");
        recordings.MapPost("/bookmarks", BookmarkAsync).Produces(StatusCodes.Status204NoContent).WithName("Video_CreateBookmark").WithSummary("Sets a bookmark in the recording of a camera");
        recordings.MapGet("/timeline", TimelineAsync).Produces<TimelineDto>().WithName("Video_GetTimeline").WithSummary("When a camera was recorded, 31 days at most");

        // Not among the operation reads: while nobody can say who was signed out, a camera is not moved (spec IDN §6.2).
        var moves = endpoints.MapGroup("/api/v1/video/cameras/{id:guid}").WithTags("Video").RequirePermission("video.ptz");
        moves.MapGet("/presets", PresetsAsync).Produces<PresetListDto>().WithName("Video_ListPresets").WithSummary("The saved positions of a camera");
        moves.MapPost("/ptz", MoveAsync).Produces(StatusCodes.Status204NoContent).WithName("Video_MoveCamera").WithSummary("One operation on a camera; a move ends after 1 s");
        moves.MapPost("/ptz/ticket", PtzTicketAsync).Produces<PtzTicketDto>().WithName("Video_RequestPtz").WithSummary("A ticket for a connection that moves a camera: good once, for 30 s, on this node");

        var exports = endpoints.MapGroup("/api/v1/video/exports").WithTags("Video").RequirePermission("video.export");
        exports.MapPost("/", ExportAsync).Produces<ExportDto>(StatusCodes.Status202Accepted).WithName("Video_RequestExport").WithSummary("Exports recordings of cameras into a file, in the background");
        exports.MapGet("/", ExportsAsync).WithPaging().Produces<PageDto<ExportDto>>().WithName("Video_ListExports").WithSummary("The exports of the caller, newest first");
        exports.MapGet("/{export:guid}", GetExportAsync).Produces<ExportDto>().WithName("Video_GetExport").WithSummary("An export of the caller");
        exports.MapGet("/approvals", ApprovalsAsync).Produces<ExportApprovalListDto>().WithName("Video_ListExportApprovals").WithSummary("The exports of others that wait for the caller");
        exports.MapPost("/{export:guid}/approve", ApproveExportAsync).Produces(StatusCodes.Status204NoContent).WithName("Video_ApproveExport").WithSummary("Approves the export of somebody else");
        exports.MapPost("/{export:guid}/reject", RejectExportAsync).Produces(StatusCodes.Status204NoContent).WithName("Video_RejectExport").WithSummary("Refuses the export of somebody else, with a reason");
        exports.MapDelete("/{export:guid}", CancelExportAsync).Produces(StatusCodes.Status204NoContent).WithName("Video_CancelExport").WithSummary("Ends an export that did not end yet");

        endpoints.MapGroup("/api/v1/video").WithTags("Video").RequirePermission("admin.health.view")
            .MapGet("/gateways", Gateways).Produces<GatewayListDto>().WithName("Video_ListGateways").WithSummary("The media gateways");

        // The ticket is the right here: a browser cannot send a token with a WebSocket.
        MapSocket(endpoints, VideoService.SocketPath, SocketAsync, TimeSpan.FromSeconds(15));

        // A client whose cable was pulled says nothing: its camera stops after 1 s all the same, but the connection should not stay for long.
        MapSocket(endpoints, VideoService.PtzPath, PtzSocketAsync, TimeSpan.FromSeconds(5));
        return endpoints;
    }

    private static void MapSocket(IEndpointRouteBuilder endpoints, string path, RequestDelegate serve, TimeSpan alive) =>
        endpoints.Map(path, endpoints.CreateApplicationBuilder().UseWebSockets(new WebSocketOptions { KeepAliveInterval = alive, KeepAliveTimeout = alive }).Use(_ => serve).Build())
            .AllowAnonymous().ExcludeFromDescription();

    private static async Task<IResult> CapabilitiesAsync(Guid id, HttpContext http, [FromServices] IVideoService video) =>
        HttpResults.From(await video.GetCapabilitiesAsync(DeviceId.From(id), Requester(http), http.RequestAborted).ConfigureAwait(false),
            c => Results.Json(new VideoCapabilitiesDto(c.Live, c.SubStream, c.Playback, c.PlaybackSpeeds, [.. Enum.GetValues<PtzFeatures>().Where(f => f != PtzFeatures.None && c.Ptz.HasFlag(f))],
                c.ExportFormats, c.ExportPassword, c.Bookmarks, c.Audio, c.Snapshot), ApiJson.Options));

    private static async Task<IResult> LiveAsync(Guid id, LiveRequest request, HttpContext http, [FromServices] IVideoService video) =>
        Ticket(await video.RequestLiveAsync(DeviceId.From(id), request.Profile ?? StreamProfile.Auto, Requester(http), http.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> PlaybackAsync(Guid id, PlaybackRequest request, HttpContext http, [FromServices] IVideoService video) =>
        Ticket(await video.RequestPlaybackAsync(DeviceId.From(id), request.Start, request.Speed ?? 1, Requester(http), http.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> PictureAsync(Guid id, HttpContext http, [FromServices] IVideoPictureService pictures) =>
        Picture(await pictures.TakeAsync(DeviceId.From(id), null, Requester(http), null, http.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> RecordedPictureAsync(Guid id, RecordedPictureRequest request, HttpContext http, [FromServices] IVideoPictureService pictures) =>
        Picture(await pictures.TakeAsync(DeviceId.From(id), request.At, Requester(http), null, http.RequestAborted).ConfigureAwait(false));

    private static IResult Picture(Result<Watchpoint.Files.Contracts.FileInfo> result) =>
        HttpResults.From(result, f => Results.Json(new PictureDto(f.Id.Value, f.Name, f.ContentType, f.Size, f.Sha256, f.CreatedAt, f.ExpiresAt), ApiJson.Options));

    private static async Task<IResult> BookmarkAsync(Guid id, BookmarkRequest request, HttpContext http, [FromServices] IVideoPictureService pictures) =>
        (await pictures.MarkAsync(DeviceId.From(id), request.At, request.Duration, request.Text, Requester(http), null, http.RequestAborted).ConfigureAwait(false)) is { IsSuccess: false } refused
            ? HttpResults.Problem(refused.Error)
            : Results.NoContent();

    private static async Task<IResult> ExportAsync(ExportRequest request, HttpContext http, [FromServices] ExportService exports) =>
        HttpResults.From(await exports.RequestAsync(request, Requester(http), http.RequestAborted).ConfigureAwait(false), e => Results.Json(exports.Shown(e), ApiJson.Options, statusCode: StatusCodes.Status202Accepted));

    private static async Task<IResult> ExportsAsync(HttpContext http, [FromServices] ExportService exports)
    {
        if (!http.Paging().TryGetValue(out var paging, out var error))
        {
            return HttpResults.Problem(error);
        }

        return HttpResults.From(await exports.ListAsync(Requester(http), paging.Page, http.RequestAborted).ConfigureAwait(false),
            p => ApiResults.Page([.. p.Items.Select(exports.Shown)], p.NextCursor));
    }

    private static async Task<IResult> GetExportAsync(Guid export, HttpContext http, [FromServices] ExportService exports) =>
        HttpResults.From(await exports.GetAsync(export, Requester(http), http.RequestAborted).ConfigureAwait(false), e => Results.Json(exports.Shown(e), ApiJson.Options));

    private static async Task<IResult> ApprovalsAsync(HttpContext http, [FromServices] ExportService exports) =>
        Results.Json(new ExportApprovalListDto([.. (await exports.ListApprovalsAsync(Requester(http), http.RequestAborted).ConfigureAwait(false)).Select(exports.Shown)]), ApiJson.Options);

    private static Task<IResult> ApproveExportAsync(Guid export, HttpContext http, [FromServices] ExportService exports) => DecideAsync(export, null, http, exports);

    private static Task<IResult> RejectExportAsync(Guid export, ExportRejection request, HttpContext http, [FromServices] ExportService exports) => DecideAsync(export, request.Reason ?? string.Empty, http, exports);

    private static async Task<IResult> DecideAsync(Guid export, string? refusal, HttpContext http, ExportService exports) =>
        (await exports.DecideAsync(export, refusal, Requester(http), http.RequestAborted).ConfigureAwait(false)) is { IsSuccess: false } refused ? HttpResults.Problem(refused.Error) : Results.NoContent();

    private static async Task<IResult> CancelExportAsync(Guid export, HttpContext http, [FromServices] ExportService exports) =>
        (await exports.CancelAsync(export, Requester(http), http.RequestAborted).ConfigureAwait(false)) is { IsSuccess: false } refused ? HttpResults.Problem(refused.Error) : Results.NoContent();

    private static IResult Ticket(Result<StreamTicket> result) =>
        HttpResults.From(result, t => Results.Json(new StreamTicketDto(t.Ticket, t.ExpiresAt, t.WsUrl, t.Info.Profile, t.Info.Codec, t.Info.Audio), ApiJson.Options));

    private static async Task<IResult> TimelineAsync(Guid id, DateTimeOffset from, DateTimeOffset to, HttpContext http, [FromServices] IVideoService video) =>
        HttpResults.From(await video.GetTimelineAsync(DeviceId.From(id), from, to, Requester(http), http.RequestAborted).ConfigureAwait(false),
            t => Results.Json(new TimelineDto(t.Recordings, t.Motion, t.Bookmarks), ApiJson.Options));

    private static async Task<IResult> PresetsAsync(Guid id, HttpContext http, [FromServices] IVideoService video) =>
        HttpResults.From(await video.GetPresetsAsync(DeviceId.From(id), Requester(http), http.RequestAborted).ConfigureAwait(false), p => Results.Json(new PresetListDto(p), ApiJson.Options));

    private static async Task<IResult> MoveAsync(Guid id, PtzRequest request, HttpContext http, [FromServices] IVideoService video) =>
        (await video.MoveAsync(DeviceId.From(id), request, Requester(http), http.RequestAborted).ConfigureAwait(false)) is { IsSuccess: false } refused ? HttpResults.Problem(refused.Error) : Results.NoContent();

    private static async Task<IResult> PtzTicketAsync(Guid id, HttpContext http, [FromServices] IVideoService video) =>
        HttpResults.From(await video.RequestPtzAsync(DeviceId.From(id), Requester(http), http.RequestAborted).ConfigureAwait(false),
            t => Results.Json(new PtzTicketDto(t.Ticket, t.ExpiresAt, t.WsUrl), ApiJson.Options));

    private static IResult Gateways([FromServices] IVideoGateways gateways) => Results.Json(new GatewayListDto(gateways.List()), ApiJson.Options);

    private static Task SocketAsync(HttpContext http)
    {
        var viewers = http.RequestServices.GetRequiredService<Viewers>();
        return ServeAsync(http, viewers.Admit, viewers.ServeAsync);
    }

    private static Task PtzSocketAsync(HttpContext http)
    {
        var sessions = http.RequestServices.GetRequiredService<PtzSessions>();
        return ServeAsync(http, sessions.Admit, sessions.ServeAsync);
    }

    private static async Task ServeAsync(HttpContext http, Func<string?, string, Result<TicketGrant>> admit, Func<TicketGrant, WebSocket, CancellationToken, Task> serve)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            await HttpResults.Problem(VideoErrors.TicketInvalidError()).ExecuteAsync(http).ConfigureAwait(false);
            return;
        }

        if (!admit(http.Request.Query["ticket"], Address(http)).TryGetValue(out var grant, out var error))
        {
            await HttpResults.Problem(error).ExecuteAsync(http).ConfigureAwait(false);
            return;
        }

        using var socket = await http.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await serve(grant, socket, http.RequestAborted).ConfigureAwait(false);
    }

    private static VideoRequester Requester(HttpContext http)
    {
        var user = http.CurrentUser();
        return new(user.UserId, user.SessionId, user.ClientKind, Address(http), user.WorkstationName, user.TokenExpiresAt);
    }

    /// <summary>The address of the client; the same one is written in two ways when the node listens on IPv6 too.</summary>
    private static string Address(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : string.Empty;
}

/// <summary>A request for live video.</summary>
/// <param name="Profile">The profile; the connector chooses without one.</param>
public sealed record LiveRequest(StreamProfile? Profile);

/// <summary>A request for a recording.</summary>
/// <param name="Start">Where to start.</param>
/// <param name="Speed">1 without one, or one of the speeds of the camera.</param>
public sealed record PlaybackRequest(DateTimeOffset Start, double? Speed);

/// <summary>A picture of a recording.</summary>
/// <param name="At">The time.</param>
public sealed record RecordedPictureRequest(DateTimeOffset At);

/// <summary>A stored picture; its content is at <c>/api/v1/files/{id}</c>.</summary>
/// <param name="Id">The file.</param>
/// <param name="Name">Its name.</param>
/// <param name="ContentType">The media type.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="Sha256">The SHA-256 of the content.</param>
/// <param name="CreatedAt">When it was stored.</param>
/// <param name="ExpiresAt">Until when it is kept.</param>
public sealed record PictureDto(Guid Id, string Name, string ContentType, long Size, string Sha256, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);

/// <summary>A bookmark to set.</summary>
/// <param name="At">The time.</param>
/// <param name="Text">1 to 500 characters.</param>
/// <param name="Duration">How long the marked part is; without it a moment.</param>
public sealed record BookmarkRequest(DateTimeOffset At, string Text, TimeSpan? Duration = null);

/// <summary>When a camera was recorded.</summary>
/// <param name="Recordings">Where there is video.</param>
/// <param name="Motion">Where something moved.</param>
/// <param name="Bookmarks">The bookmarks.</param>
public sealed record TimelineDto(IReadOnlyList<VideoRange> Recordings, IReadOnlyList<VideoRange> Motion, IReadOnlyList<VideoBookmark> Bookmarks);

/// <summary>A ticket for a stream.</summary>
/// <param name="Ticket">The ticket.</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
/// <param name="WsUrl">Where to connect, on the node that answered.</param>
/// <param name="Profile">The profile.</param>
/// <param name="Codec">The codec, if known.</param>
/// <param name="Audio">Whether the stream has sound.</param>
public sealed record StreamTicketDto(string Ticket, DateTimeOffset ExpiresAt, string WsUrl, StreamProfile Profile, string? Codec, bool Audio);

/// <summary>The saved positions of a camera.</summary>
/// <param name="Items">The positions.</param>
public sealed record PresetListDto(IReadOnlyList<PtzPreset> Items);

/// <summary>A ticket for a connection that moves a camera.</summary>
/// <param name="Ticket">The ticket.</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
/// <param name="WsUrl">Where to connect, on the node that answered.</param>
public sealed record PtzTicketDto(string Ticket, DateTimeOffset ExpiresAt, string WsUrl);

/// <summary>What a camera can do.</summary>
/// <param name="Live">Live video.</param>
/// <param name="SubStream">A small stream besides the main one.</param>
/// <param name="Playback">Recordings.</param>
/// <param name="PlaybackSpeeds">The speeds besides 1.</param>
/// <param name="Ptz">What it can move.</param>
/// <param name="ExportFormats">The content types of exports.</param>
/// <param name="ExportPassword">Whether an export can have a password.</param>
/// <param name="Bookmarks">Whether bookmarks can be set.</param>
/// <param name="Audio">Whether it has sound.</param>
/// <param name="Snapshot">Whether a picture can be stored.</param>
public sealed record VideoCapabilitiesDto(bool Live, bool SubStream, bool Playback, IReadOnlyList<double> PlaybackSpeeds, IReadOnlyList<PtzFeatures> Ptz,
    IReadOnlyList<string> ExportFormats, bool ExportPassword, bool Bookmarks, bool Audio, bool Snapshot);

/// <summary>The media gateways.</summary>
/// <param name="Items">The gateways.</param>
public sealed record GatewayListDto(IReadOnlyList<GatewayStatus> Items);
