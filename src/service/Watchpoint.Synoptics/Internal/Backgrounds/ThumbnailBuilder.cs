using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>
/// The small picture of a plan for lists (spec SYN §5.2): its raster background and nothing drawn on it, so that it shows
/// nobody more than the background they may see. A plan without one has none.
/// </summary>
internal sealed class ThumbnailBuilder(IFileStore files)
{
    /// <summary>The PNG, or <see langword="null"/>: no raster background, or one that cannot be read here. Never fails a publish.</summary>
    public async Task<byte[]?> OfAsync(Guid file, string? kind, CancellationToken ct)
    {
        if (kind == "tiles")
        {
            // Level 0 of an archive is the whole picture in one tile.
            if (await TileArchive.ReadTileAsync(FileRanges.Of(files, FileId.From(file)), 0, 0, 0, ct).ConfigureAwait(false) is not { } tile)
            {
                return null;
            }

            using var top = new MemoryStream(tile);
            return Of(top);
        }

        if (kind != "image" || !(await files.OpenAsync(FileId.From(file), null, ct).ConfigureAwait(false)).TryGetValue(out var content, out _))
        {
            return null;
        }

        await using (content.ConfigureAwait(false))
        {
            return Of(content.Stream);
        }
    }

    private static byte[]? Of(Stream picture)
    {
        using var decoded = Pictures.Decode(picture).Bitmap;
        return decoded is null ? null : Pictures.Thumbnail(decoded);
    }
}
