using System.Xml;
using SkiaSharp;

namespace Watchpoint.Synoptics.Internal.Backgrounds;

/// <summary>Why a picture cannot be a background.</summary>
internal enum PictureProblem
{
    /// <summary>It is not a picture that can be read to its end.</summary>
    Broken,

    /// <summary>It has more pixels than a node decodes.</summary>
    TooLarge,

    /// <summary>One side is longer than a tile archive takes.</summary>
    TooLong,
}

/// <summary>The result of looking at or decoding a picture.</summary>
internal sealed record Decoded(SKBitmap? Bitmap, int Width, int Height, PictureProblem? Problem);

/// <summary>
/// Reading raster pictures with Skia. The header is read first and decides whether anything is decoded at all; a picture that
/// does not decode to its end is refused, never half taken. SVG is not rendered here.
/// </summary>
internal static class Pictures
{
    /// <summary>Above this a picture is not decoded: it takes four bytes a pixel (400 MB).</summary>
    public const long MaxPixels = 100_000_000;

    /// <summary>Above this a picture for a list is not made from the file itself (64 MB decoded).</summary>
    public const long MaxThumbnailSource = 16_000_000;

    /// <summary>The largest SVG kept as vector: its bytes.</summary>
    public const long MaxSvgBytes = 5 * 1024 * 1024;

    /// <summary>The largest SVG kept as vector: its nodes.</summary>
    public const int MaxSvgNodes = 50_000;

    public const int ThumbnailSide = 320;

    /// <summary>What the header says: the size as the picture is shown, and why nothing is to be decoded. No pixel is read.</summary>
    public static Decoded Measure(Stream picture)
    {
        using var data = SKData.Create(picture);
        using var codec = data is null ? null : SKCodec.Create(data);
        return codec is null ? new Decoded(null, 0, 0, PictureProblem.Broken) : Header(codec);
    }

    /// <summary>The pixels, turned the way the file says (the orientation a phone writes), as a browser shows them.</summary>
    public static Decoded Decode(Stream picture)
    {
        using var data = SKData.Create(picture);
        using var codec = data is null ? null : SKCodec.Create(data);
        if (codec is null)
        {
            return new Decoded(null, 0, 0, PictureProblem.Broken);
        }

        var header = Header(codec);
        if (header.Problem is not null)
        {
            return header;
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(info) || codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            bitmap.Dispose();
            return header with { Problem = PictureProblem.Broken };
        }

        if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
        {
            return header with { Bitmap = bitmap };
        }

        using (bitmap)
        {
            return header with { Bitmap = Upright(bitmap, codec.EncodedOrigin, header.Width, header.Height) };
        }
    }

    private static Decoded Header(SKCodec codec)
    {
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width <= 0 || height <= 0)
        {
            return new Decoded(null, 0, 0, PictureProblem.Broken);
        }

        // From LeftTop on the picture lies on a side: what is shown has width and height exchanged.
        if (codec.EncodedOrigin >= SKEncodedOrigin.LeftTop)
        {
            (width, height) = (height, width);
        }

        PictureProblem? problem = Math.Max(width, height) > TileArchive.MaxSide ? PictureProblem.TooLong
            : (long)width * height > MaxPixels ? PictureProblem.TooLarge : null;
        return new Decoded(null, width, height, problem);
    }

    private static SKBitmap Upright(SKBitmap picture, SKEncodedOrigin origin, int width, int height)
    {
        var turned = new SKBitmap(new SKImageInfo(width, height, picture.ColorType, picture.AlphaType));
        using var canvas = new SKCanvas(turned);
        var (w, h) = (width, height);
        canvas.SetMatrix(origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, w, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, w, -1, 0, h, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, h, 0, 0, 1),
            _ => SKMatrix.Identity,
        });
        canvas.DrawBitmap(picture, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        return turned;
    }

    /// <summary>The tiles of a picture, level 0 first, then row by row. The picture is halved from level to level.</summary>
    public static IEnumerable<byte[]> Tiles(SKBitmap picture, TilePyramid pyramid, Action<int>? progress, CancellationToken ct)
    {
        var levels = new SKBitmap[pyramid.Levels];
        levels[^1] = picture;
        try
        {
            for (var z = pyramid.Levels - 2; z >= 0; z--)
            {
                ct.ThrowIfCancellationRequested();
                levels[z] = Resize(levels[z + 1], pyramid.Size(z));
            }

            var (done, count) = (0, pyramid.Count);
            for (var z = 0; z < pyramid.Levels; z++)
            {
                var (columns, rows) = pyramid.Tiles(z);
                for (var row = 0; row < rows; row++)
                {
                    for (var column = 0; column < columns; column++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var bounds = SKRectI.Create(column * pyramid.TileSize, row * pyramid.TileSize,
                            Math.Min(pyramid.TileSize, levels[z].Width - (column * pyramid.TileSize)), Math.Min(pyramid.TileSize, levels[z].Height - (row * pyramid.TileSize)));
                        using var tile = new SKBitmap();
                        if (!levels[z].ExtractSubset(tile, bounds))
                        {
                            throw new InvalidOperationException("A tile lies outside its level.");
                        }

                        yield return Png(tile);
                        progress?.Invoke(++done * 100 / count);
                    }
                }
            }
        }
        finally
        {
            foreach (var level in levels.Take(pyramid.Levels - 1))
            {
                level?.Dispose();
            }
        }
    }

    /// <summary>A PNG of at most 320 pixels a side.</summary>
    public static byte[] Thumbnail(SKBitmap picture)
    {
        var scale = Math.Min(1.0, (double)ThumbnailSide / Math.Max(picture.Width, picture.Height));
        using var small = Resize(picture, (Math.Max(1, (int)(picture.Width * scale)), Math.Max(1, (int)(picture.Height * scale))));
        return Png(small);
    }

    /// <summary>Whether an SVG the file store has checked is small enough to be shown as it is.</summary>
    public static bool SvgFits(Stream svg, long length)
    {
        if (length > MaxSvgBytes)
        {
            return false;
        }

        try
        {
            using var reader = XmlReader.Create(svg, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var nodes = 0;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && ++nodes > MaxSvgNodes)
                {
                    return false;
                }
            }

            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static SKBitmap Resize(SKBitmap picture, (int Width, int Height) size) =>
        picture.Resize(picture.Info.WithSize(size.Width, size.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
        ?? throw new InvalidOperationException("A picture could not be resized.");

    private static byte[] Png(SKBitmap picture)
    {
        using var data = picture.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("A picture could not be encoded.");
        return data.ToArray();
    }
}
