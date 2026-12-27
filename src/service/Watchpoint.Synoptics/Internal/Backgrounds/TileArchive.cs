using System.Buffers.Binary;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>The size of a tiled background and how many zoom levels it has: level 0 fits one tile, the last is the full picture.</summary>
internal sealed record TilePyramid(int Width, int Height, int TileSize, int Levels)
{
    public static TilePyramid Of(int width, int height, int tileSize = 512)
    {
        var levels = 1;
        for (var side = Math.Max(width, height); side > tileSize; side = (side + 1) / 2)
        {
            levels++;
        }

        return new TilePyramid(width, height, tileSize, levels);
    }

    /// <summary>The pixels of a level: halved, rounded up, once per level below the last.</summary>
    public (int Width, int Height) Size(int level)
    {
        var (width, height) = (Width, Height);
        for (var i = level; i < Levels - 1; i++)
        {
            (width, height) = ((width + 1) / 2, (height + 1) / 2);
        }

        return (width, height);
    }

    public (int Columns, int Rows) Tiles(int level)
    {
        var (width, height) = Size(level);
        return ((width + TileSize - 1) / TileSize, (height + TileSize - 1) / TileSize);
    }

    public bool Has(int level, int column, int row) =>
        level >= 0 && level < Levels && column >= 0 && row >= 0 && column < Tiles(level).Columns && row < Tiles(level).Rows;

    public int Count => Enumerable.Range(0, Levels).Sum(z => Tiles(z).Columns * Tiles(z).Rows);
}

/// <summary>
/// The one file of a tiled background (<c>*.wptiles</c>): a header, an index of fixed width and the PNG tiles. A tile is found
/// by two reads of the index, whatever the size of the picture.
/// </summary>
internal static class TileArchive
{
    public const string ContentType = "application/octet-stream";

    /// <summary>The longest side of an archive: what is longer is neither written nor read.</summary>
    public const int MaxSide = 30_000;

    private static readonly byte[] _magic = "WPT1"u8.ToArray();

    private const int HeaderSize = 4 + (4 * 4);
    private const int EntrySize = 8 + 4;
    private const int MaxTileBytes = 4 * 512 * 512;

    /// <summary>The signature of a PNG, then its header chunk up to the height.</summary>
    private const int PngHead = 8 + 4 + 4 + 4 + 4;

    /// <summary>Writes the archive; <paramref name="tiles"/> gives each tile's PNG, level by level, row by row.</summary>
    public static void Write(Stream target, TilePyramid pyramid, IEnumerable<byte[]> tiles)
    {
        var count = pyramid.Count;
        Span<byte> header = stackalloc byte[HeaderSize];
        _magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], pyramid.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], pyramid.Height);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], pyramid.TileSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], pyramid.Levels);
        target.Write(header);
        var index = new byte[count * EntrySize];
        target.Write(index);
        var written = 0;
        foreach (var tile in tiles)
        {
            BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(written * EntrySize), target.Position);
            BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan((written * EntrySize) + 8), tile.Length);
            target.Write(tile);
            written++;
        }

        if (written != count)
        {
            throw new InvalidOperationException($"{written} tiles written, {count} expected.");
        }

        target.Position = HeaderSize;
        target.Write(index);
        target.Position = target.Length;
    }

    /// <summary>The pyramid of an archive; <see langword="null"/> when the file is none.</summary>
    public static async ValueTask<TilePyramid?> ReadPyramidAsync(ReadAt read, CancellationToken ct)
    {
        if (await read(0, HeaderSize, ct).ConfigureAwait(false) is not { } header || !header.AsSpan(0, 4).SequenceEqual(_magic))
        {
            return null;
        }

        var pyramid = new TilePyramid(
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4)), BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8)),
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12)), BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16)));
        return pyramid is { Width: > 0 and <= MaxSide, Height: > 0 and <= MaxSide, TileSize: 512, Levels: > 0 and <= 8 }
            && pyramid.Levels == TilePyramid.Of(pyramid.Width, pyramid.Height).Levels ? pyramid : null;
    }

    /// <summary>
    /// Whether an archive that was not made here holds what one made here would: the header, the index, and one PNG of the right size for each
    /// tile, one after the other to the end of the file. Of a PNG its header is read, as for any picture (FIL §6.3).
    /// </summary>
    public static async ValueTask<bool> IsWellFormedAsync(ReadAt read, long length, CancellationToken ct)
    {
        if (await ReadPyramidAsync(read, ct).ConfigureAwait(false) is not { } pyramid
            || await read(HeaderSize, pyramid.Count * EntrySize, ct).ConfigureAwait(false) is not { } index)
        {
            return false;
        }

        long next = HeaderSize + index.Length;
        var number = 0;
        for (var level = 0; level < pyramid.Levels; level++)
        {
            var (width, height) = pyramid.Size(level);
            var (columns, rows) = pyramid.Tiles(level);
            for (var tile = 0; tile < columns * rows; tile++, number++)
            {
                var offset = BinaryPrimitives.ReadInt64LittleEndian(index.AsSpan(number * EntrySize));
                var size = BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan((number * EntrySize) + 8));
                if (offset != next || size is < PngHead or > MaxTileBytes || await read(offset, PngHead, ct).ConfigureAwait(false) is not { } head
                    || !IsPng(head, Math.Min(pyramid.TileSize, width - (tile % columns * pyramid.TileSize)), Math.Min(pyramid.TileSize, height - (tile / columns * pyramid.TileSize))))
                {
                    return false;
                }

                next += size;
            }
        }

        return next == length;
    }

    private static bool IsPng(ReadOnlySpan<byte> head, int width, int height) =>
        head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) && head[12..16].SequenceEqual("IHDR"u8)
        && BinaryPrimitives.ReadInt32BigEndian(head[16..]) == width && BinaryPrimitives.ReadInt32BigEndian(head[20..]) == height;

    /// <summary>A tile's PNG of an archive whose pyramid is known; <see langword="null"/> when there is no tile at that address.</summary>
    public static async ValueTask<byte[]?> ReadTileAsync(ReadAt read, TilePyramid pyramid, int level, int column, int row, CancellationToken ct)
    {
        if (!pyramid.Has(level, column, row))
        {
            return null;
        }

        var number = Enumerable.Range(0, level).Sum(z => pyramid.Tiles(z).Columns * pyramid.Tiles(z).Rows) + (row * pyramid.Tiles(level).Columns) + column;
        if (await read(HeaderSize + (number * EntrySize), EntrySize, ct).ConfigureAwait(false) is not { } entry)
        {
            return null;
        }

        var offset = BinaryPrimitives.ReadInt64LittleEndian(entry);
        var length = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(8));
        return offset < HeaderSize || length <= 0 || length > MaxTileBytes ? null : await read(offset, length, ct).ConfigureAwait(false);
    }
}

/// <summary>Exactly <paramref name="length"/> bytes of an archive from <paramref name="offset"/>, or <see langword="null"/>.</summary>
internal delegate ValueTask<byte[]?> ReadAt(long offset, int length, CancellationToken ct);

/// <summary>Reading a stored file in pieces, each opened on its own: nothing stays open between two tiles.</summary>
internal static class FileRanges
{
    public static ReadAt Of(IFileStore files, FileId file) => async (offset, length, ct) =>
    {
        if (!(await files.OpenAsync(file, new ByteRange(offset, length), ct).ConfigureAwait(false)).TryGetValue(out var content, out _))
        {
            return null;
        }

        await using (content.ConfigureAwait(false))
        {
            var bytes = new byte[length];
            return await content.Stream.ReadAtLeastAsync(bytes, length, throwOnEndOfStream: false, ct).ConfigureAwait(false) == length ? bytes : null;
        }
    };
}
