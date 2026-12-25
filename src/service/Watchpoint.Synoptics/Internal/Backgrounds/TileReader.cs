using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Synoptics.Internal.Reading;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>Tiles of a background, under the file's own rule, asked again for every tile: a right can go at any moment.</summary>
internal sealed class TileReader(IFileStore files, IFileReferences references, PlanFileAccess access)
{
    public async Task<Result<TilePyramid>> PyramidAsync(FileId file, UserId user, ISight sight, CancellationToken ct) =>
        await ReadAsync<TilePyramid>(file, user, sight, async read => await TileArchive.ReadPyramidAsync(read, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task<Result<byte[]>> TileAsync(FileId file, int level, int column, int row, UserId user, ISight sight, CancellationToken ct) =>
        await ReadAsync<byte[]>(file, user, sight, async read => await TileArchive.ReadTileAsync(read, level, column, row, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    private async Task<Result<T>> ReadAsync<T>(FileId file, UserId user, ISight sight, Func<ReadAt, Task<T?>> read, CancellationToken ct)
        where T : class
    {
        var notFound = Error.NotFound(FileErrors.FileNotFound, ("id", file.Value.ToString("D")));
        if (!(await files.GetInfoAsync(file, ct).ConfigureAwait(false)).TryGetValue(out var info, out _) || info.Category.Code != SynopticTypes.TilesCategory
            || !await access.MayReadAsync(info, await references.GetAsync(file, ct).ConfigureAwait(false), user, sight, ct).ConfigureAwait(false))
        {
            return notFound;
        }

        // A blob that is elsewhere or gone answers as any file does (FIL §8), found by asking for its first byte.
        if (!(await files.OpenAsync(file, new ByteRange(0, 1), ct).ConfigureAwait(false)).TryGetValue(out var first, out var gone))
        {
            return gone;
        }

        await first.DisposeAsync().ConfigureAwait(false);
        return await read(FileRanges.Of(files, file)).ConfigureAwait(false) is { } found ? found : notFound;
    }
}
