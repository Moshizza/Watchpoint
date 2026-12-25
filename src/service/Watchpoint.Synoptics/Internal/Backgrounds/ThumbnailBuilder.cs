using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>
/// The small picture of a plan for lists (spec SYN §5.2): its raster background and nothing drawn on it, so that it shows
/// nobody more than the background they may see. A plan without one has none.
/// </summary>
internal sealed class ThumbnailBuilder(IFileStore files, ILogger<ThumbnailBuilder> logger)
{
    /// <summary>
    /// The PNG, or <see langword="null"/>: no raster background, one that cannot be read here, or a picture too big to decode
    /// within a publish. It never fails a publish.
    /// </summary>
    public async Task<byte[]?> OfAsync(Guid file, string? kind, CancellationToken ct)
    {
        try
        {
            return kind switch
            {
                "tiles" => await OfTilesAsync(FileId.From(file), ct).ConfigureAwait(false),
                "image" => await OfPictureAsync(FileId.From(file), ct).ConfigureAwait(false),
                _ => null,
            };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            SynopticsLog.ThumbnailFailed(logger, e, file);
            return null;
        }
    }

    private async Task<byte[]?> OfTilesAsync(FileId file, CancellationToken ct)
    {
        // Level 0 of an archive is the whole picture in one tile.
        var read = FileRanges.Of(files, file);
        if (await TileArchive.ReadPyramidAsync(read, ct).ConfigureAwait(false) is not { } pyramid
            || await TileArchive.ReadTileAsync(read, pyramid, 0, 0, 0, ct).ConfigureAwait(false) is not { } tile)
        {
            return null;
        }

        using var top = new MemoryStream(tile);
        return Of(top);
    }

    private async Task<byte[]?> OfPictureAsync(FileId file, CancellationToken ct)
    {
        // The header first: a download cannot seek, so the pixels are a second opening.
        if (await ReadAsync(file, content => Pictures.Measure(content), ct).ConfigureAwait(false) is not { Problem: null } header
            || (long)header.Width * header.Height > Pictures.MaxThumbnailSource)
        {
            return null;
        }

        return await ReadAsync(file, Of, ct).ConfigureAwait(false);
    }

    private async Task<T?> ReadAsync<T>(FileId file, Func<Stream, T?> read, CancellationToken ct)
        where T : class
    {
        if (!(await files.OpenAsync(file, null, ct).ConfigureAwait(false)).TryGetValue(out var content, out _))
        {
            return null;
        }

        await using (content.ConfigureAwait(false))
        {
            return read(content.Stream);
        }
    }

    private static byte[]? Of(Stream picture)
    {
        using var decoded = Pictures.Decode(picture).Bitmap;
        return decoded is null ? null : Pictures.Thumbnail(decoded);
    }
}
