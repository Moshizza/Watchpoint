using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Synoptics.Internal.Reading;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>
/// Tiles of a background, under the file's own rule, asked again for every tile: a right can go at any moment. Only the
/// pyramid is kept, because an archive never changes.
/// </summary>
internal sealed class TileReader(IFileStore files, IFileReferences references, PlanFileAccess access)
{
    private const int Kept = 100;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TilePyramid> _pyramids = [];
    private readonly Queue<Guid> _oldest = new();

    public async Task<Result<TilePyramid>> PyramidAsync(FileId file, UserId user, ISight sight, CancellationToken ct)
    {
        if (!await MayReadAsync(file, user, sight, ct).ConfigureAwait(false))
        {
            return NotFound(file);
        }

        lock (_gate)
        {
            if (_pyramids.TryGetValue(file.Value, out var known))
            {
                return known;
            }
        }

        if (await ElsewhereAsync(file, ct).ConfigureAwait(false) is { } gone)
        {
            return gone;
        }

        if (await TileArchive.ReadPyramidAsync(FileRanges.Of(files, file), ct).ConfigureAwait(false) is not { } pyramid)
        {
            return NotFound(file);
        }

        lock (_gate)
        {
            if (_pyramids.TryAdd(file.Value, pyramid))
            {
                _oldest.Enqueue(file.Value);
                if (_oldest.Count > Kept)
                {
                    _pyramids.Remove(_oldest.Dequeue());
                }
            }
        }

        return pyramid;
    }

    public async Task<Result<byte[]>> TileAsync(FileId file, int level, int column, int row, UserId user, ISight sight, CancellationToken ct)
    {
        if (!(await PyramidAsync(file, user, sight, ct).ConfigureAwait(false)).TryGetValue(out var pyramid, out var refused))
        {
            return refused;
        }

        if (await TileArchive.ReadTileAsync(FileRanges.Of(files, file), pyramid, level, column, row, ct).ConfigureAwait(false) is { } tile)
        {
            return tile;
        }

        return pyramid.Has(level, column, row) && await ElsewhereAsync(file, ct).ConfigureAwait(false) is { } gone ? gone : NotFound(file);
    }

    private async Task<bool> MayReadAsync(FileId file, UserId user, ISight sight, CancellationToken ct) =>
        (await files.GetInfoAsync(file, ct).ConfigureAwait(false)).TryGetValue(out var info, out _) && info.Category.Code == SynopticTypes.TilesCategory
        && await access.MayReadAsync(info, await references.GetAsync(file, ct).ConfigureAwait(false), user, sight, ct).ConfigureAwait(false);

    /// <summary>A blob that is elsewhere or gone answers as any file does (FIL §8), found by asking for its first byte.</summary>
    private async Task<Error?> ElsewhereAsync(FileId file, CancellationToken ct)
    {
        if (!(await files.OpenAsync(file, new ByteRange(0, 1), ct).ConfigureAwait(false)).TryGetValue(out var first, out var gone))
        {
            return gone;
        }

        await first.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    private static Error NotFound(FileId file) => Error.NotFound(FileErrors.FileNotFound, ("id", file.Value.ToString("D")));
}
