using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Reading;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>
/// Makes an uploaded file a background (spec SYN §6): a raster picture becomes a tile archive, a small SVG stays as it is.
/// One picture at a time per node; a node that stops cancels the work and removes what was half done, and asking again starts
/// over.
/// </summary>
internal sealed class BackgroundService(
    IFileStore files, IFileReferences references, PlanFileAccess access, ILogger<BackgroundService> logger) : IDisposable
{
    public const string JobKind = "synoptics.background";

    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>The file, when the caller may read it and it can be a background; otherwise the refusal, before any work.</summary>
    public async Task<Result<FileInfo>> CheckAsync(FileId file, UserId user, ISight sight, CancellationToken ct)
    {
        if (!(await files.GetInfoAsync(file, ct).ConfigureAwait(false)).TryGetValue(out var info, out _) || info.State != FileState.Available
            || info.Category.Code != SynopticTypes.PlanCategory
            || !await access.MayReadAsync(info, await references.GetAsync(file, ct).ConfigureAwait(false), user, sight, ct).ConfigureAwait(false))
        {
            return Error.NotFound(FileErrors.FileNotFound, ("id", file.Value.ToString("D")));
        }

        if (info.ContentType is not ("image/png" or "image/jpeg" or "image/svg+xml"))
        {
            return Unsupported("type", info.ContentType);
        }

        if (!(await files.OpenAsync(file, null, ct).ConfigureAwait(false)).TryGetValue(out var content, out var gone))
        {
            return gone;
        }

        // What the header already says is answered here, with the size and the limit: the error of a job carries no arguments.
        await using (content.ConfigureAwait(false))
        {
            if (info.ContentType == "image/svg+xml")
            {
                return Pictures.SvgFits(content.Stream, info.Size) ? info : SvgTooLarge();
            }

            var header = Pictures.Measure(content.Stream);
            return header.Problem is null ? info : Refusal(header, info.ContentType);
        }
    }

    public async Task<Result<JsonElement?>> ProcessAsync(FileInfo source, UserId user, IJobProgress progress, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var started = Stopwatch.GetTimestamp();
            if (!(await files.OpenAsync(source.Id, null, ct).ConfigureAwait(false)).TryGetValue(out var content, out var gone))
            {
                return gone;
            }

            await using (content.ConfigureAwait(false))
            {
                if (source.ContentType == "image/svg+xml")
                {
                    return Pictures.SvgFits(content.Stream, source.Size)
                        ? Answer(source.Id, "svg", null)
                        : Failed(SvgTooLarge());
                }

                return await TileAsync(source, content.Stream, user, started, progress, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _one.Dispose();

    private async Task<Result<JsonElement?>> TileAsync(FileInfo source, Stream content, UserId user, long started, IJobProgress progress, CancellationToken ct)
    {
        var picture = Pictures.Decode(content);
        using var decoded = picture.Bitmap;
        if (decoded is null)
        {
            return Failed(Refusal(picture, source.ContentType));
        }

        var pyramid = TilePyramid.Of(decoded.Width, decoded.Height);
        // The file disappears with its handle. Where an open file can be removed, its name goes at once, so that even a
        // process that is killed leaves nothing.
        var path = Path.Combine(Path.GetTempPath(), $"wp-tiles-{Guid.CreateVersion7():N}.tmp");
        var archive = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        await using (archive.ConfigureAwait(false))
        {
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(path);
            }

            TileArchive.Write(archive, pyramid, Pictures.Tiles(decoded, pyramid, p => progress.Report(Math.Min(p, 99)), ct));
            archive.Position = 0;
            var stored = await files.PutAsync(
                new NewFile(Path.GetFileNameWithoutExtension(source.Name) + ".wptiles", TileArchive.ContentType, SynopticTypes.TilesCategory, user,
                    SynopticConfigApplier.OwnerModule, Generated: true),
                archive, ct).ConfigureAwait(false);
            if (!stored.TryGetValue(out var tiles, out var refused))
            {
                return Failed(refused);
            }

            var (count, elapsed) = (pyramid.Count, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            SynopticsLog.BackgroundProcessed(logger, tiles.Id.Value, "tiles", count, elapsed);
            return Answer(tiles.Id, "tiles", pyramid);
        }
    }

    private static Error Unsupported(string reason, string contentType) =>
        Error.Create(ErrorKind.Validation, SynopticErrors.BackgroundUnsupported, ("reason", reason), ("type", contentType));

    private static Error SvgTooLarge() =>
        Error.Create(ErrorKind.Validation, SynopticErrors.BackgroundTooLarge, ("limit", "svg"), ("maxBytes", Pictures.MaxSvgBytes), ("maxNodes", Pictures.MaxSvgNodes));

    private static Error Refusal(Decoded picture, string contentType) => picture.Problem switch
    {
        PictureProblem.TooLarge => Error.Create(ErrorKind.Validation, SynopticErrors.BackgroundTooLarge, ("limit", "pixels"),
            ("width", picture.Width), ("height", picture.Height), ("maxPixels", Pictures.MaxPixels)),
        PictureProblem.TooLong => Error.Create(ErrorKind.Validation, SynopticErrors.BackgroundTooLarge, ("limit", "side"),
            ("width", picture.Width), ("height", picture.Height), ("maxSide", TileArchive.MaxSide)),
        _ => Unsupported("broken", contentType),
    };

    private Result<JsonElement?> Failed(Error error)
    {
        SynopticsLog.BackgroundFailed(logger, error.Code.Value);
        return error;
    }

    private static Result<JsonElement?> Answer(FileId file, string kind, TilePyramid? pyramid) =>
        (JsonElement?)JsonSerializer.SerializeToElement(new
        {
            file = file.Value,
            kind,
            width = pyramid?.Width,
            height = pyramid?.Height,
        });
}
