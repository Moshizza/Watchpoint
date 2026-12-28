using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal;
using Watchpoint.Files.Internal.Access;
using Watchpoint.Files.Internal.Http;
using Watchpoint.Files.Internal.Signing;
using Watchpoint.Files.Internal.Uploads;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files;

/// <summary>The metadata of a file as the API returns it.</summary>
public sealed record FileDto(Guid Id, string Name, string ContentType, long Size, string Sha256, string Category, DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt, IReadOnlyDictionary<string, string> Metadata);

/// <summary>A new resumable upload.</summary>
public sealed record CreateUploadBody(string? Name, string? Category, long Size, string? Sha256 = null, string? ContentType = null,
    string? OwnerModule = null, string? EntityType = null, Guid? EntityId = null, string? Role = null);

/// <summary>An address that begins one download until <see cref="ExpiresAt"/> (spec FIL §6.6).</summary>
public sealed record DownloadTicketDto(string Url, DateTimeOffset ExpiresAt);

/// <summary>A resumable upload; <see cref="Received"/> holds <c>[first, last]</c> byte ranges, <see cref="FileId"/> the file once done.</summary>
public sealed record UploadDto(Guid UploadId, long Size, long ChunkSize, DateTimeOffset ExpiresAt, IReadOnlyList<long[]> Received,
    Guid? FileId = null);

/// <summary>The REST endpoints of the file store (spec FIL §6).</summary>
public static class FilesEndpoints
{
    /// <summary>The largest single-request upload; larger files are uploaded in chunks.</summary>
    public const long MaxSimpleBytes = 100 * 1024 * 1024;

    // A larger completion answers 202 with a job.
    private const long JobBytes = 500L * 1024 * 1024;

    private const long Envelope = 64 * 1024;

    /// <summary>Maps <c>/api/v1/files</c>. What a user may do is asked of each category's policy.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapFilesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/api/v1/files").WithTags("Files");
        group.MapPost(string.Empty, UploadAsync).RequireAuthentication()
            .WithMetadata(new RequestSizeLimitAttribute(MaxSimpleBytes + Envelope)).DisableAntiforgery()
            .WithName("Files_Upload").Produces<FileDto>(StatusCodes.Status201Created);
        group.MapPost("uploads", CreateUploadAsync).RequireAuthentication().WithName("Files_CreateUpload").Produces<UploadDto>(StatusCodes.Status201Created);
        group.MapGet("uploads/{id:guid}", GetUploadAsync).RequireAuthentication().WithName("Files_GetUpload").Produces<UploadDto>();
        group.MapDelete("uploads/{id:guid}", CancelUploadAsync).RequireAuthentication().WithName("Files_CancelUpload")
            .Produces(StatusCodes.Status204NoContent);
        group.MapPut("uploads/{id:guid}", WriteChunkAsync).RequireAuthentication()
            .WithMetadata(new RequestSizeLimitAttribute(UploadSessionService.ChunkSize))
            .WithName("Files_UploadChunk").Produces<UploadDto>();
        group.MapPost("uploads/{id:guid}/complete", CompleteAsync).RequireAuthentication()
            .WithName("Files_CompleteUpload").Produces<FileDto>(StatusCodes.Status201Created);
        group.MapGet("{id:guid}", GetAsync).RequireAuthentication().WithName("Files_Get").Produces<FileDto>();

        // Open to all: a signed address carries its own right, and the handler asks for sign-in when there is none.
        group.MapGet("{id:guid}/content", DownloadAsync).AllowAnonymous().CarriesOwnRight().WithName("Files_Download")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream");
        group.MapPost("{id:guid}/ticket", TicketAsync).RequireAuthentication().WithName("Files_RequestDownload").Produces<DownloadTicketDto>()
            .WithSummary("An address that downloads a file once, for this session, on this node");
        group.MapDelete("{id:guid}", DeleteAsync).RequireAuthentication().WithName("Files_Delete").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static async Task<IResult> UploadAsync(HttpContext http, [FromServices] FileAccessControl access, [FromServices] IFileCategories categories,
        [FromServices] FileStore store, string? category, string? ownerModule, string? entityType, Guid? entityId, string? role)
    {
        var ct = http.RequestAborted;
        if (category is null || categories.Find(category) is not { } found)
        {
            return HttpResults.Problem(Error.Unprocessable(FileErrors.CategoryUnknown, ("category", category)));
        }

        var target = Target(ownerModule, entityType, entityId, role);
        var user = http.CurrentUser();

        // Every check that needs no byte of the body comes first.
        if (await access.RefuseUploadAsync(found.Code, target, user, ct).ConfigureAwait(false) is { } refused)
        {
            return HttpResults.Problem(refused);
        }

        var max = Math.Min(found.MaxFileBytes, MaxSimpleBytes);
        if (http.Request.ContentLength > max + Envelope)
        {
            return HttpResults.Problem(ApiErrors.RequestTooLarge(max));
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = max + Envelope;
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary) is not { Length: > 0 and <= 200 } boundary)
        {
            return Malformed();
        }

        // Read part by part: nothing is buffered to a temporary folder outside the file store.
        var reader = new MultipartReader(boundary.Value!, http.Request.Body);
        var section = await reader.ReadNextSectionAsync(ct).ConfigureAwait(false);
        if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
            || (HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName) is not { Length: > 0 } name))
        {
            return Malformed();
        }

        var file = new NewFile(name.Value!, section.ContentType, found.Code, user.UserId, null, InitialReference: target is null
            ? null
            : new FileRef(default, target.OwnerModule, target.EntityType, target.EntityId, target.Role));
        var stored = await store.PutAsync(file, section.Body, ct).ConfigureAwait(false);
        return Created(stored);
    }

    private static async Task<IResult> CreateUploadAsync(CreateUploadBody? body, HttpContext http, [FromServices] FileAccessControl access,
        [FromServices] IFileCategories categories, [FromServices] UploadSessionService uploads)
    {
        var ct = http.RequestAborted;
        if (body is not { Name: { } name, Category: { } category } || categories.Find(category) is null)
        {
            return HttpResults.Problem(Error.Unprocessable(FileErrors.CategoryUnknown, ("category", body?.Category)));
        }

        var target = Target(body.OwnerModule, body.EntityType, body.EntityId, body.Role);
        var user = http.CurrentUser();
        if (await access.RefuseUploadAsync(category, target, user, ct).ConfigureAwait(false) is { } refused)
        {
            return HttpResults.Problem(refused);
        }

        var created = await uploads.CreateAsync(new NewUpload(name, category, body.Size, body.Sha256, body.ContentType, target), user.UserId, ct)
            .ConfigureAwait(false);
        return HttpResults.From(created, s => Results.Json(Dto(s), ApiJson.Options, statusCode: StatusCodes.Status201Created));
    }

    private static async Task<IResult> GetUploadAsync(Guid id, HttpContext http, [FromServices] UploadSessionService uploads) =>
        HttpResults.From(await uploads.GetAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), s => ApiResults.Ok(Dto(s)));

    // The session is the user's own: no policy is asked to give it up.
    private static async Task<IResult> CancelUploadAsync(Guid id, HttpContext http, [FromServices] UploadSessionService uploads) =>
        HttpResults.From(await uploads.CancelAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), () => Results.NoContent());

    private static async Task<IResult> WriteChunkAsync(Guid id, HttpContext http, [FromServices] UploadSessionService uploads)
    {
        if (!ContentRangeHeaderValue.TryParse(http.Request.Headers.ContentRange.ToString(), out var range)
            || range is not { From: { } first, To: { } last, Length: { } total } || http.Request.ContentLength != last - first + 1)
        {
            return HttpResults.Problem(Error.Unprocessable(FileErrors.UploadRangeInvalid));
        }

        var written = await uploads.WriteAsync(id, http.CurrentUser().UserId, first, last, total, http.Request.Body, http.RequestAborted)
            .ConfigureAwait(false);
        return HttpResults.From(written, s => ApiResults.Ok(Dto(s)));
    }

    private static async Task<IResult> CompleteAsync(Guid id, HttpContext http, [FromServices] FileAccessControl access,
        [FromServices] UploadSessionService uploads, [FromServices] IJobRegistry jobs)
    {
        var ct = http.RequestAborted;
        var user = http.CurrentUser();
        var found = await uploads.GetAsync(id, user.UserId, ct).ConfigureAwait(false);
        if (!found.TryGetValue(out var session, out var error))
        {
            return HttpResults.Problem(error);
        }

        // Rights may have gone since the upload began.
        if (await access.RefuseUploadAsync(session.Category, session.Target, user, ct).ConfigureAwait(false) is { } refused)
        {
            return HttpResults.Problem(refused);
        }

        var userId = user.UserId;
        if (session.Size <= JobBytes || session.FileId is not null)
        {
            return Created(await uploads.CompleteAsync(id, userId, ct).ConfigureAwait(false));
        }

        return ApiResults.Accepted(jobs.Start("files.upload", userId, async (_, jobCt) =>
        {
            var stored = await uploads.CompleteAsync(id, userId, jobCt).ConfigureAwait(false);
            return stored.TryGetValue(out var file, out var failed)
                ? (Result<System.Text.Json.JsonElement?>)System.Text.Json.JsonSerializer.SerializeToElement(Dto(file), ApiJson.Options)
                : failed;
        }));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, [FromServices] FileAccessControl access) =>
        id == Guid.Empty
            ? NotFound(id)
            : HttpResults.From(await access.ReadableAsync(FileId.From(id), http.CurrentUser(), http.RequestAborted).ConfigureAwait(false),
                f => ApiResults.Ok(Dto(f)));

    private static async Task<IResult> DownloadAsync(Guid id, HttpContext http, [FromServices] FileAccessControl access, [FromServices] FileUrlService urls,
        [FromServices] IFileStore store, [FromServices] IAuditSink audit, [FromServices] FilesMetrics metrics, [FromServices] DownloadAudit downloads, [FromServices] DownloadTickets tickets,
        [FromServices] ISessionRegistry sessions, [FromServices] IUserDirectory users, [FromServices] IPermissionEvaluator evaluator, [FromServices] TimeProvider time, long? exp, Guid? u, string? disposition, string? kid, string? sig, string? ticket)
    {
        var ct = http.RequestAborted;
        if (id == Guid.Empty)
        {
            return NotFound(id);
        }

        FileInfo file;
        Guid userId;
        DownloadTickets.Lease? lease = null;
        if (ticket is not null)
        {
            var info = await store.GetInfoAsync(FileId.From(id), ct).ConfigureAwait(false);
            var exists = info.TryGetValue(out var wanted, out var missing);
            var goesOn = exists ? DownloadResult.GoesOn(http.Request, wanted!) : http.Request.Headers.ContainsKey(HeaderNames.Range);

            // The ticket first: whoever has none does not hear whether there is such a file.
            if (!tickets.Use(ticket, FileId.From(id), AddressOf(http), goesOn).TryGetValue(out var use, out var refused))
            {
                return HttpResults.Problem(refused);
            }

            try
            {
                if (!exists)
                {
                    return HttpResults.Problem(missing!);
                }

                // The session and the right may have gone since the ticket was given, or since the cut.
                var user = new DownloadUser(use.Grant.User, users, evaluator, time);
                var session = await sessions.GetAsync(user.SessionId, ct).ConfigureAwait(false);
                if (!user.IsAuthenticated || sessions.IsRevoked(user.SessionId) || !session.TryGetValue(out var found, out _) || found.RevokedAt is not null || found.ExpiresAt <= time.GetUtcNow())
                {
                    return HttpResults.Problem(Error.Forbidden(FileErrors.UrlExpired));
                }

                var readable = await access.ReadableAsync(wanted!.Id, user, ct).ConfigureAwait(false);
                if (!readable.TryGetValue(out var allowed, out var error))
                {
                    return HttpResults.Problem(error);
                }

                (file, userId, lease) = (allowed, user.UserId.Value, use);
            }
            finally
            {
                if (lease is null)
                {
                    use.Dispose();
                }
            }
        }
        else if (sig is not null)
        {
            var refused = exp is { } expires && u is { } user && disposition is not null && kid is not null
                ? await urls.VerifyAsync(id, new SignedQuery(expires, user, disposition, kid, sig), ct).ConfigureAwait(false)
                : Error.Forbidden(FileErrors.InvalidSignature);
            if (refused is not null)
            {
                return HttpResults.Problem(refused);
            }

            var info = await store.GetInfoAsync(FileId.From(id), ct).ConfigureAwait(false);
            if (!info.TryGetValue(out var signed, out var missing))
            {
                return HttpResults.Problem(missing);
            }

            (file, userId) = (signed, u!.Value);
        }
        else
        {
            var current = http.CurrentUser();
            if (!current.IsAuthenticated)
            {
                return HttpResults.Problem(Error.Create(ErrorKind.Unauthenticated, "common.unauthenticated"));
            }

            var readable = await access.ReadableAsync(FileId.From(id), current, ct).ConfigureAwait(false);
            if (!readable.TryGetValue(out var allowed, out var error))
            {
                return HttpResults.Problem(error);
            }

            (file, userId) = (allowed, current.UserId.Value);
        }

        return new DownloadResult(file, store, inline: lease is null && disposition == "inline")
        {
            Ended = () => lease?.Dispose(),
            Sending = async token =>
            {
                metrics.Downloaded(file.Category.Code);
                if (file.Category.Sensitive && downloads.Due(userId, file.Id.Value))
                {
                    // Names, not ids, for who reads the log; the id stands for a user who is gone.
                    var name = http.RequestServices.GetService<IUserNames>()?.NameOf(UserId.From(userId)) ?? userId.ToString("D");
                    var written = false;
                    try
                    {
                        await audit.WriteAsync(new AuditRecord(new AuditAction("files.downloaded"), AuditOutcome.Success,
                            AuditActor.User(userId, name), [new AuditObjectRef("files.file", file.Id.Value, file.Name)], null, null,
                            AuditSeverity.Sensitive), token).ConfigureAwait(false);
                        written = true;
                    }
                    finally
                    {
                        if (!written)
                        {
                            downloads.Forget(userId, file.Id.Value);
                        }
                    }
                }

                lease?.Sent();
            },
        };
    }

    private static async Task<IResult> TicketAsync(Guid id, HttpContext http, [FromServices] FileAccessControl access, [FromServices] DownloadTickets tickets)
    {
        if (id == Guid.Empty)
        {
            return NotFound(id);
        }

        var user = http.CurrentUser();
        var readable = await access.ReadableAsync(FileId.From(id), user, http.RequestAborted).ConfigureAwait(false);
        if (!readable.TryGetValue(out var file, out var error))
        {
            return HttpResults.Problem(error);
        }

        http.Response.Headers.CacheControl = "no-store";
        return HttpResults.From(tickets.Issue(new DownloadGrant(file.Id, new DownloadHolder(user.UserId, user.SessionId, user.ClientKind, user.WorkstationId), AddressOf(http))),
            t => ApiResults.Ok(new DownloadTicketDto($"/api/v1/files/{file.Id.Value:D}/content?ticket={t.Ticket}", t.ExpiresAt)));
    }

    private static string? AddressOf(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext http, [FromServices] FileAccessControl access, [FromServices] IFileStore store)
    {
        var ct = http.RequestAborted;
        if (id == Guid.Empty)
        {
            return NotFound(id);
        }

        var user = http.CurrentUser();
        var readable = await access.ReadableAsync(FileId.From(id), user, ct).ConfigureAwait(false);
        if (!readable.TryGetValue(out var file, out var error))
        {
            return HttpResults.Problem(error);
        }

        return await access.CanDeleteAsync(file, user, ct).ConfigureAwait(false)
            ? HttpResults.From(await store.DeleteAsync(file.Id, "api", ct).ConfigureAwait(false), () => Results.NoContent())
            : Forbidden();
    }

    private static UploadTarget? Target(string? ownerModule, string? entityType, Guid? entityId, string? role) =>
        ownerModule is { Length: > 0 and <= 100 } && entityType is { Length: > 0 and <= 100 } && entityId is { } id && role is null or { Length: <= 100 }
            ? new UploadTarget(ownerModule, entityType, id, role)
            : null;

    private static IResult Created(Result<FileInfo> stored) =>
        HttpResults.From(stored, f => Results.Json(Dto(f), ApiJson.Options, statusCode: StatusCodes.Status201Created));

    private static FileDto Dto(FileInfo f) => new(f.Id.Value, f.Name, f.ContentType, f.Size, f.Sha256, f.Category.Code, f.CreatedAt, f.ExpiresAt, f.Metadata);

    private static UploadDto Dto(UploadSession s) => new(s.UploadId, s.Size, s.ChunkSize, s.ExpiresAt, s.Received, s.FileId);

    private static IResult Forbidden() => HttpResults.Problem(Error.Forbidden("common.forbidden"));

    private static IResult Malformed() =>
        HttpResults.Problem(Error.Create(ErrorKind.Validation, "common.value.invalid_format", ("expected", "multipart/form-data with one file")));

    private static IResult NotFound(Guid id) => HttpResults.Problem(Error.NotFound(FileErrors.FileNotFound, ("id", id.ToString("D"))));
}
