using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Watchpoint.Files.Contracts;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal.Http;

/// <summary>
/// The answer to a download (spec FIL §6.1). Everything here may have come from a user, so nothing is rendered by a browser
/// but a PNG or JPEG the caller asks to see inline: the rest is an attachment, not sniffed, and sandboxed.
/// </summary>
internal sealed class DownloadResult(FileInfo file, IFileStore store, bool inline) : IResult
{
    private static readonly string[] _inline = ["image/png", "image/jpeg"];

    /// <summary>Called when bytes are about to be sent.</summary>
    public Func<CancellationToken, ValueTask>? Sending { get; init; }

    /// <summary>Called when nothing is sent any more, whatever the reason.</summary>
    public Action? Ended { get; init; }

    /// <summary>Whether a request asks for a later part of the file only.</summary>
    public static bool GoesOn(HttpRequest request, FileInfo file)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Range(request.GetTypedHeaders(), new EntityTagHeaderValue("\"" + file.Sha256 + "\""), file.Size, out var unsatisfiable) is { Offset: > 0 } || unsatisfiable;
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        try
        {
            await SendAsync(httpContext).ConfigureAwait(false);
        }
        finally
        {
            Ended?.Invoke();
        }
    }

    private async Task SendAsync(HttpContext httpContext)
    {
        var request = httpContext.Request;
        var response = httpContext.Response;
        var etag = new EntityTagHeaderValue("\"" + file.Sha256 + "\"");
        Protect(response);
        response.Headers.ETag = etag.ToString();
        response.Headers.AcceptRanges = "bytes";
        response.Headers.CacheControl = file.Category.Sensitive ? "private, no-store" : "private, no-cache";

        var typed = request.GetTypedHeaders();
        if (typed.IfNoneMatch is { Count: > 0 } known && known.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(etag, useStrongComparison: false)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        var range = Range(typed, etag, file.Size, out var unsatisfiable);
        if (unsatisfiable)
        {
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            response.Headers.ContentRange = "bytes */" + file.Size.ToString(CultureInfo.InvariantCulture);
            return;
        }

        var opened = await store.OpenAsync(file.Id, range, httpContext.RequestAborted).ConfigureAwait(false);
        if (!opened.TryGetValue(out var content, out var error))
        {
            response.Headers.Remove(HeaderNames.ETag);
            await Watchpoint.Api.Contracts.HttpResults.Problem(error).ExecuteAsync(httpContext).ConfigureAwait(false);
            return;
        }

        await using (content.ConfigureAwait(false))
        {
            if (Sending is not null)
            {
                await Sending(httpContext.RequestAborted).ConfigureAwait(false);
            }

            var disposition = new ContentDispositionHeaderValue(inline && _inline.Contains(file.ContentType) ? "inline" : "attachment");
            disposition.SetHttpFileName(file.Name);
            response.Headers.ContentDisposition = disposition.ToString();
            response.ContentType = file.ContentType.StartsWith("text/", StringComparison.Ordinal) ? file.ContentType + "; charset=utf-8" : file.ContentType;
            response.ContentLength = content.Length;
            if (range is not null)
            {
                response.StatusCode = StatusCodes.Status206PartialContent;
                response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture,
                    $"bytes {content.Offset}-{content.Offset + content.Length - 1}/{file.Size}");
            }

            if (!HttpMethods.IsHead(request.Method))
            {
                await content.Stream.CopyToAsync(response.Body, httpContext.RequestAborted).ConfigureAwait(false);
            }
        }
    }

    private void Protect(HttpResponse response)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = file.ContentType == "image/svg+xml"
            ? "default-src 'none'; style-src 'unsafe-inline'; sandbox"
            : "default-src 'none'; sandbox";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    // One range; several at once are answered with the whole file, which the protocol allows.
    private static ByteRange? Range(Microsoft.AspNetCore.Http.Headers.RequestHeaders headers, EntityTagHeaderValue etag, long size, out bool unsatisfiable)
    {
        unsatisfiable = false;
        if (headers.Range is not { Unit.Value: "bytes", Ranges.Count: 1 } header
            || (headers.IfRange is { } condition && (condition.EntityTag is not { } tag || !tag.Compare(etag, useStrongComparison: true))))
        {
            return null;
        }

        var one = header.Ranges.First();
        var from = one.From ?? Math.Max(0, size - one.To!.Value);
        var to = one.From is null ? size - 1 : Math.Min(one.To ?? size - 1, size - 1);
        unsatisfiable = from >= size || to < from;
        return unsatisfiable ? null : new ByteRange(from, to - from + 1);
    }
}
